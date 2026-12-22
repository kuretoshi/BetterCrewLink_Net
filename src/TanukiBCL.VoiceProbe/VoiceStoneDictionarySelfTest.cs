using System.Text.Json;

namespace TanukiBCL.VoiceProbe;

internal static class VoiceStoneDictionarySelfTest
{
    public static int Run()
    {
        static VoiceStoneDictionaryData Parse(string json) { using var document = JsonDocument.Parse(json); return VoiceStoneDictionaryStore.Parse(document.RootElement); }
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        var data = Parse("""{"schema":1,"entries":[{"word":"もち"},{"word":"もちの神","readings":["もちのかみ"]},{"word":"ＮＧ","readings":["えぬじー"]}]}""");
        foreach (string text in new[] { "もちの神", "えっと、もちの神です", "もちの 神", "もちのかみ" })
            Check(VoiceStoneDictionaryStore.Select(text, 4, data) == (true, "もちの神"), "Compound/reading selection");
        Check(VoiceStoneDictionaryStore.Select("もちの神", 3, data) == (true, null), "No prefix fallback above room limit");
        Check(VoiceStoneDictionaryStore.Select("別の言葉", 12, data) == (false, null), "Unregistered fallback");
        Check(VoiceStoneDictionaryStore.Select("NGよりもちの神", 12, data) == (true, "NG"), "Leftmost normalized spelling");
        using var tokens = JsonDocument.Parse("""[{"word":"もちの","conf":0.9},{"word":"神","conf":0.95}]""");
        using var uncertain = JsonDocument.Parse("""[{"word":"もちの","conf":0.9},{"word":"神","conf":0.2}]""");
        Check(VoiceStoneDictionaryStore.SelectTokens(tokens.RootElement, true, 4, data) == (true, "もちの神"), "Whole confident compound");
        Check(VoiceStoneDictionaryStore.SelectTokens(tokens.RootElement, false, 4, data) == (false, null), "No partial result");
        Check(VoiceStoneDictionaryStore.SelectTokens(uncertain.RootElement, true, 4, data) == (true, null), "Keep confidence requirement");
        foreach (string bad in new[] { """{"schema":2,"entries":[]}""", """{"schema":1,"entries":[{"word":"猫 犬"}]}""", """{"schema":1,"entries":[{"word":"NG"},{"word":"ｎｇ"}]}""" })
        {
            bool rejected = false; try { Parse(bad); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "Invalid dictionary rejected");
        }
        using var shared = JsonDocument.Parse("""{"schema":1,"entries":[{"word":"もちの神","readings":[]}],"ready":true,"revision":1}""");
        Check(VoiceStoneDictionaryStore.ValidRoom(shared.RootElement), "Valid room metadata");
        Check(VoiceStoneDictionaryStore.ForRoom(shared.RootElement).Entries[0].Word == "もちの神", "Recognition uses room snapshot");
        Check(VoiceStoneDictionaryStore.ForRoom(null).Entries.Length == 0, "No private dictionary fallback before sync");
        using var waiting = JsonDocument.Parse("""{"schema":1,"entries":[{"word":"もちの神"}],"ready":false,"revision":0}""");
        Check(VoiceStoneDictionaryStore.ForRoom(waiting.RootElement).Entries.Length == 0, "Wait for host snapshot");
        var participant = new GameMemory.AmongUsState { GameState = GameMemory.GameState.Lobby, IsHost = false };
        Check(!VoiceStoneDictionaryAccess.Editable(participant), "Participant readonly");
        Check(VoiceStoneDictionaryAccess.Read(participant).Dictionary.Entries.Length == 0, "Participant has no private fallback");
        bool denied=false; try { VoiceStoneDictionaryAccess.Save(participant, data); } catch(InvalidOperationException) { denied=true; }
        Check(denied, "Participant save rejected before touching storage");
        participant.IsHost=true;Check(VoiceStoneDictionaryAccess.Editable(participant), "Host can edit");
        var sharedWords = Parse("""{"schema":1,"entries":[{"word":"醤油","readings":["しょうゆ","しょーゆ"]},{"word":"変身","readings":["へんちん"]},{"word":"蒸着","readings":["ちゃくそう"]},{"word":"承認","readings":["しょうにんです"]}]}""");
        Check(VoiceStoneDictionaryStore.Apply("ショーユとしょうゆ",sharedWords)=="醤油と醤油", "Multiple registered readings and katakana");
        Check(VoiceStoneDictionaryStore.StoneText("ぼくはしょーゆが好き",6,sharedWords)=="ぼくは醤油が", "Stone uses the sentence prefix after dictionary correction");
        Check(VoiceStoneSpeech.Prefix("インポスターが来た",8)=="インポスターが来", "Prefix crosses word boundaries");
        Check(VoiceStoneSpeech.Prefix("𠮷野家です",1)=="𠮷", "Prefix does not split Unicode scalars");
        Check(VoiceStoneSpeech.Prefix("えっと、猫です。",8)=="えっと猫です", "Punctuation is excluded, not function words");
        Check(VoiceStoneSpeech.Prefix("猫\n犬",8)==null && VoiceStoneSpeech.Prefix("<b>猫",8)==null, "Malformed transcripts cannot be placed");
        var katakana = Parse("""{"schema":1,"entries":[{"word":"醤油","readings":["ショーユ"]}]}""");
        Check(VoiceStoneDictionaryStore.Select("しょーゆ", 4, katakana).Word == "醤油", "Stone also folds registered katakana readings");
        Check(NosHeroSpeech.HeardForbiddenWord("しょーゆです", ["醤油"], true, sharedWords), "NG uses dictionary without relying on IME");
        Check(!NosHeroSpeech.HeardForbiddenWord("しょーゆです", ["醤油"], false, sharedWords), "Dictionary cannot kill from partial result");
        Check(NosHeroSpeech.HeardTransformation("へんちん", [], true, sharedWords), "Default hero trigger uses dictionary");
        Check(NosHeroSpeech.HeardTransformation("ちゃくそう", ["蒸着"], true, sharedWords), "Custom hero trigger uses dictionary");
        Check(NosHeroSpeech.HeardTransformation("ショウニンデス", ["承認"], true, sharedWords), "Authentication uses dictionary");
        Check(!NosHeroSpeech.HeardTransformation("へんちん", ["蒸着"], true, sharedWords), "Unrelated role trigger cannot match");
        string directory = Path.Combine(Path.GetTempPath(), "tanuki-dictionary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new VoiceStoneDictionaryStore(directory);
            Check(store.Load().Entries.Length == 0, "Missing file starts empty");
            store.Save(data); Check(store.Load().Entries.Length == 3, "Shared-file round trip");
            string path = Path.Combine(directory, "VoiceStoneDictionary.json");
            byte[] before = File.ReadAllBytes(path);
            bool rejected = false;
            try { store.Save(new(1, [new("<猫>", [])])); } catch (ArgumentException) { rejected = true; }
            Check(rejected && File.ReadAllBytes(path).SequenceEqual(before), "Invalid edits preserve saved words");
            File.WriteAllBytes(path, new byte[VoiceStoneDictionaryStore.MaximumBytes + 1]);
            rejected = false; try { store.Load(); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "Read limit");
            store.Save(data); Check(Directory.GetFiles(directory).Length == 1, "Temporary files cleaned");
        }
        finally { foreach (string file in Directory.GetFiles(directory)) File.Delete(file); Directory.Delete(directory); }
        Console.WriteLine("PASS: Voice Stone dictionary compounds, aliases, limits, confidence and isolated storage.");
        return 0;
    }
}
