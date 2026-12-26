using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TanukiBCL.VoiceProbe;

public sealed record VoiceStoneDictionaryEntry(string Word, string[] Readings);
public sealed record VoiceStoneDictionaryData(int Schema, VoiceStoneDictionaryEntry[] Entries);

public sealed class VoiceStoneDictionaryStore(string directory)
{
    public const int MaximumBytes = 8192;
    public static VoiceStoneDictionaryData Empty => new(1, []);
    public static VoiceStoneDictionaryStore Current { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TanukiBCL"));
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private string FilePath => Path.Combine(directory, "VoiceStoneDictionary.json");
    private static string MatchText(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Where(c => !char.IsWhiteSpace(c)));

    public static VoiceStoneDictionaryData Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schema", out var schema)
            || !schema.TryGetInt32(out int version) || version != 1
            || !value.TryGetProperty("entries", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 100)
            throw new ArgumentException("登録辞書の形式が正しくありません。100語まで登録できます。");
        var entries = new List<VoiceStoneDictionaryEntry>();
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("word", out var raw)
                || raw.ValueKind != JsonValueKind.String || raw.GetString() is not { Length: <= 64 } input)
                throw new ArgumentException("単語は1〜12文字で入力してください。");
            string word = input.Trim().Normalize(NormalizationForm.FormKC);
            if (!VoiceStoneSpeech.ValidWord(word, 12)) throw new ArgumentException("単語は空白・記号を含めず、1〜12文字で入力してください。");
            if (!words.Add(MatchText(word))) throw new ArgumentException("同じ単語がすでに登録されています。");
            var readings = Readings(row);
            entries.Add(new(word, readings.ToArray()));
        }
        var result = new VoiceStoneDictionaryData(1, entries.ToArray());
        if (JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions).Length > MaximumBytes)
            throw new ArgumentException("登録辞書の容量を超えています。");
        return result;
    }

    private static string SpeechKey(string text) => new(MatchText(text).Select(c => c is >= (char)0x30a1 and <= (char)0x30f6 ? (char)(c - 0x60) : c).ToArray());
    internal static string? StoneText(string text, int maximum, VoiceStoneDictionaryData dictionary)
    {
        if (text.Length > 4096 || text.EnumerateRunes().Any(r => Rune.IsControl(r) || Rune.GetUnicodeCategory(r) == UnicodeCategory.Format || r.Value is '<' or '>')) return null;
        string[] source;
        try { source = text.Normalize(NormalizationForm.FormKC).EnumerateRunes().Where(r => !Rune.IsWhiteSpace(r)).Select(r => r.ToString()).ToArray(); }
        catch (ArgumentException) { return null; }
        var choices = dictionary.Entries.SelectMany(entry => new[] { entry.Word }.Concat(entry.Readings)
            .Select(alias => (From: SpeechKey(alias), Length: alias.Normalize(NormalizationForm.FormKC).EnumerateRunes().Count(r => !Rune.IsWhiteSpace(r)), To: entry.Word)))
            .OrderByDescending(p => p.Length).ToArray();
        var result = new StringBuilder();
        for (int offset = 0; offset < source.Length;)
        {
            var match = choices.FirstOrDefault(p => p.From.Length > 0 && SpeechKey(string.Concat(source.Skip(offset).Take(p.Length))) == p.From);
            result.Append(match.From == null ? source[offset] : match.To);
            offset += match.From == null ? 1 : match.Length;
            if (result.Length > 4096) return null;
        }
        return VoiceStoneSpeech.Prefix(result.ToString(), maximum);
    }
    public static string Apply(string text, VoiceStoneDictionaryData dictionary, bool reading = false)
    {
        if (text.Length > 4096) return "";
        string input = SpeechKey(text);
        var choices = dictionary.Entries.SelectMany(entry => new[] { entry.Word }.Concat(entry.Readings)
            .Select(word => (From: SpeechKey(word), To: SpeechKey(reading ? entry.Readings.FirstOrDefault() ?? entry.Word : entry.Word))))
            .Where(p => p.From.Length > 0).OrderByDescending(p => p.From.Length).GroupBy(p => p.From[0]).ToDictionary(g => g.Key, g => g.ToArray());
        var result = new StringBuilder();
        for (int offset = 0; offset < input.Length;)
        {
            var match = choices.TryGetValue(input[offset], out var options)
                ? options.FirstOrDefault(p => input.AsSpan(offset).StartsWith(p.From, StringComparison.Ordinal)) : default;
            if (match.From != null) { result.Append(match.To); offset += match.From.Length; }
            else result.Append(input[offset++]);
            if (result.Length > 4096) return "";
        }
        return result.ToString();
    }

    public static bool ValidRoom(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } v) return false;
        try
        {
            if (!v.TryGetProperty("ready", out var ready) || ready.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !v.TryGetProperty("revision", out var revision) || !revision.TryGetInt64(out long n) || n is < 0 or > 9_007_199_254_740_991
                || v.TryGetProperty("error", out var error) && (error.ValueKind != JsonValueKind.String || error.GetString()!.Length > 256)) return false;
            _ = Parse(v); return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException) { return false; }
    }
    public static VoiceStoneDictionaryData ForRoom(JsonElement? value) => ValidRoom(value) && value!.Value.GetProperty("ready").GetBoolean() ? Parse(value.Value) : Empty;

    public VoiceStoneDictionaryData Load()
    {
        try
        {
            using var file = File.OpenRead(FilePath);
            byte[] bytes = new byte[MaximumBytes + 1];
            int length = 0;
            while (length < bytes.Length) { int n = file.Read(bytes, length, bytes.Length - length); if (n == 0) break; length += n; }
            if (length > MaximumBytes) throw new InvalidDataException("登録辞書の容量を超えています。");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            return Parse(json.RootElement);
        }
        catch (FileNotFoundException) { return Empty; }
        catch (DirectoryNotFoundException) { return Empty; }
    }
    public VoiceStoneDictionaryData LoadSafe()
    {
        try { return Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { return Empty; }
    }
    public VoiceStoneDictionaryData Save(VoiceStoneDictionaryData dictionary)
    {
        using var json = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(dictionary, JsonOptions));
        var valid = Parse(json.RootElement);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(valid, JsonOptions);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"VoiceStoneDictionary-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(true); }
            File.Move(temporary, FilePath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return valid;
    }

    public static (bool Matched, string? Word) Select(string text, int maximum, VoiceStoneDictionaryData dictionary)
    {
        if (text.Length > 4096) return (false, null);
        string transcript = SpeechKey(text);
        (int Position, int Length, string Word)? best = null;
        foreach (var entry in dictionary.Entries)
            foreach (string alias in new[] { entry.Word }.Concat(entry.Readings))
            {
                string needle = SpeechKey(alias);
                int position = transcript.IndexOf(needle, StringComparison.Ordinal), length = needle.EnumerateRunes().Count();
                if (position >= 0 && (best is not { } old || position < old.Position || position == old.Position && length > old.Length))
                    best = (position, length, entry.Word);
            }
        return best is { } found ? (true, VoiceStoneSpeech.ValidWord(found.Word, maximum) ? found.Word : null) : (false, null);
    }
    public static (bool Matched, string? Word) SelectTokens(JsonElement? tokens, bool final, int maximum, VoiceStoneDictionaryData dictionary)
    {
        if (!final || tokens is not { ValueKind: JsonValueKind.Array } rows || rows.GetArrayLength() > 64) return (false, null);
        var text = new StringBuilder(); var run = new StringBuilder(); var runs = new List<string>();
        foreach (var token in rows.EnumerateArray())
        {
            string word = token.ValueKind == JsonValueKind.Object && token.TryGetProperty("word", out var w)
                && w.ValueKind == JsonValueKind.String && w.GetString() is { Length: <= 64 } raw ? raw : "";
            text.Append(word);
            bool confident = word.Length > 0 && (!token.TryGetProperty("conf", out var c)
                || c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out double score) && double.IsFinite(score) && score >= .55);
            if (confident) run.Append(word); else { runs.Add(run.ToString()); run.Clear(); }
        }
        runs.Add(run.ToString());
        var selected = Select(text.ToString(), maximum, dictionary);
        if (!selected.Matched || selected.Word == null) return selected;
        return (true, runs.Any(r => Select(r, maximum, dictionary).Word == selected.Word) ? selected.Word : null);
    }
    private static List<string> Readings(JsonElement row)
    {
        var readings = new List<string>();
        if (row.TryGetProperty("readings", out var aliases))
        {
            if (aliases.ValueKind != JsonValueKind.Array || aliases.GetArrayLength() > 3)
                throw new ArgumentException("別の表記・読み方は単語ごとに3件までです。");
            foreach (var alias in aliases.EnumerateArray())
            {
                if (alias.ValueKind != JsonValueKind.String || alias.GetString() is not { Length: <= 128 } spelling)
                    throw new ArgumentException("読み方は32文字以内で入力してください。");
                string reading = spelling.Trim().Normalize(NormalizationForm.FormKC);
                if (reading.EnumerateRunes().Count() is < 1 or > 32
                    || !reading.EnumerateRunes().All(r => Rune.IsLetterOrDigit(r) || r.Value is 'ー' or '々'))
                    throw new ArgumentException("読み方は空白・記号を含めず、32文字以内で入力してください。");
                if (!readings.Contains(reading)) readings.Add(reading);
            }
        }
        return readings;
    }

}
