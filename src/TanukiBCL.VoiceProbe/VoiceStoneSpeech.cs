using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TanukiBCL.VoiceProbe;

internal static class VoiceStoneSpeech
{
    internal static string? Prefix(string text, int maximum)
    {
        if (text.Length > 4096 || maximum is < 1 or > 12) return null;
        string normalized;
        try { normalized = text.Normalize(NormalizationForm.FormKC); } catch (ArgumentException) { return null; }
        var result = new StringBuilder();
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format || rune.Value is '<' or '>') return null;
            if (Rune.IsWhiteSpace(rune) || "、。,.!！?？・:：;；…「」『』（）()【】[]\"'".Contains(rune.ToString(), StringComparison.Ordinal)) continue;
            if (!Rune.IsLetterOrDigit(rune) && rune.Value is not ('ー' or '々')) return null;
            result.Append(rune.ToString());
        }
        string prefix = string.Concat(result.ToString().EnumerateRunes().Take(maximum).Select(r => r.ToString()));
        return ValidWord(prefix, maximum) ? prefix : null;
    }
    internal static bool ValidWord(string? value, int maximum)
    {
        if (value is null || value.Length > 64 || maximum is < 1 or > 12 || value != value.Normalize(NormalizationForm.FormKC)) return false;
        int length = new StringInfo(value).LengthInTextElements;
        if (length < 1 || length > maximum) return false;
        return value.EnumerateRunes().All(r => Rune.IsLetterOrDigit(r) || r.Value is 'ー' or '々');
    }
    internal static string? Extract(JsonElement? tokens, bool final, int maximum)
    {
        string? text = Transcript(tokens, final);
        return text == null ? null : Prefix(text, maximum);
    }
    internal static string? Transcript(JsonElement? tokens, bool final)
    {
        if (!final || tokens is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() > 64) return null;
        var result = new StringBuilder();
        foreach (var token in array.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Object || !token.TryGetProperty("word", out var text) || text.ValueKind != JsonValueKind.String) return null;
            if (token.TryGetProperty("conf", out var confidence) && (confidence.ValueKind != JsonValueKind.Number || !confidence.TryGetDouble(out double c) || !double.IsFinite(c) || c < .55)) break;
            string? raw = text.GetString();
            if (raw is null || raw.Length > 64) return null;
            result.Append(raw);
        }
        return result.Length == 0 ? null : result.ToString();
    }
}
