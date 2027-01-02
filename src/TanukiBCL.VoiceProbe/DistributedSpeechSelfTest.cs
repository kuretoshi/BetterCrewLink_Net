using System.Text.Json;
using TanukiBCL.VoiceProbe.GameMemory;

namespace TanukiBCL.VoiceProbe;

internal static class DistributedSpeechSelfTest
{
    public static int Run()
    {
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); }
        foreach (bool host in new[] { false, true })
        foreach (var platform in new string?[] { null, "desktop", "web", "mobile" })
        {
            Check(NosHeroSpeech.RecogniseHere(true, host, platform), "Local microphone stays local");
            Check(NosHeroSpeech.RecogniseHere(false, host, platform) == (host && platform is "web" or "mobile"), "Remote routing");
        }
        var room = new AmongUsState { LobbyCode = "SPEECH", ClientId = 11, HostId = 11, IsHost = true };
        var ask = JsonSerializer.SerializeToElement(new { speechHostId = 11 });
        var ack = JsonSerializer.SerializeToElement(new { speechAccepted = new[] { 22 } });
        var route = VoiceServerProbe.SpeechPeer.Read(room, 22, "desktop", ask, 100);
        Check(route.Delegated && route.Current(room, 22, 150), "Desktop requests the current host");
        Check(!route.Current(room, 33, 150) && !route.Current(room, 22, 6600), "Identity and expiry");
        Check(NosHeroSpeech.RecogniseHere(false, true, "desktop", route.Delegated), "Delegated PC stream");
        Check(!NosHeroSpeech.RecogniseHere(false, false, "desktop", true), "No guest processes other PCs");
        Check(!VoiceServerProbe.SpeechPeer.Read(room, 22, "desktop", ack, 100).Delegated, "No implicit PC fallback");
        room.ClientId = 22; room.IsHost = false;
        var confirmed = VoiceServerProbe.SpeechPeer.Read(room, 11, "desktop", ack, 100);
        Check(confirmed.Delegated && !NosHeroSpeech.RecogniseHere(true, false, null, confirmed.Delegated), "Confirmed host takes over");
        Check(!VoiceServerProbe.SpeechPeer.Read(room, 33, "desktop", ack, 100).Delegated, "Ignore non-host acknowledgement");
        room.HostId = 33;
        Check(!confirmed.Current(room, 11, 101), "Host migration revokes acknowledgement");
        Check(NosHeroSpeech.HeardForbiddenWord("イン ポスターだ", ["いんぽすたー"], true), "Kana and spaces");
        foreach (string text in new[] { "エヌジーワード", "えぬじいわーど", "これはエヌ・ジー ワードです", "Ｎ Ｇワード" })
            Check(NosHeroSpeech.HeardForbiddenWord(text, ["NGワード"], true), "NG initialism matches its Japanese reading");
        Check(NosHeroSpeech.HeardForbiddenWord("これはNGワードです", ["えぬじーわーど"], true), "Initialism matching is symmetric");
        foreach (string text in new[] { "エヌワード", "エムジーワード", "songワード" })
            Check(!NosHeroSpeech.HeardForbiddenWord(text, ["NGワード"], true), "Different letters and English suffixes cannot kill");
        Check(!NosHeroSpeech.HeardForbiddenWord("エヌジーワード", ["NGワード"], false), "Partial initialism result cannot kill");
        foreach (string sentence in new[] { "タスクを終わらせます", "今からタスクを終わらせます", "最後に残ったのはタスク", "今から、タ ス クを終わらせます！", "いまからたすくをおわらせます" })
        {
            Check(NosHeroSpeech.HeardForbiddenWord(sentence, ["タスク", "たすく"], true), "Assigned NG word anywhere in a complete sentence");
            Check(!NosHeroSpeech.HeardForbiddenWord(sentence, ["タスク", "たすく"], false), "An unfinished sentence cannot kill");
        }
        Check(!NosHeroSpeech.HeardForbiddenWord("今から投票します", ["タスク", "たすく"], true), "A sentence without the assigned NG word cannot kill");
        Check(NosHeroSpeech.HeardForbiddenWord("今日は一日中タスクです", ["一日"], true), "A contextual IME reading cannot hide the literal NG word");
        Check(NosHeroSpeech.HeardForbiddenWord("そのうたがいい", ["うた"], true), "The preceding vowel cannot absorb the start of the NG word");
        Check(NosHeroSpeech.HeardForbiddenWord("そのウタゴエが好きです", ["歌声", "うたごえ"], true), "Explicit reading in a mixed sentence");
        Check(!NosHeroSpeech.HeardForbiddenWord("今日は一日中タスクです", ["一日"], false), "Even a literal hit must be final");
        Check(!NosHeroSpeech.HeardForbiddenWord("今日は一回だけです", ["一日"], true), "An incomplete word cannot kill");
        var compound = new VoiceStoneDictionaryData(1, [new("緊急会議", ["ぼたん"])]);
        Check(NosHeroSpeech.HeardForbiddenWord("今から緊急会議を開きます", ["会議"], true, compound), "A longer dictionary entry cannot erase a literal hit");
        Check(NosHeroSpeech.HeardForbiddenWord("今からぼたんを押します", ["緊急会議"], true, compound), "Dictionary reading in a sentence with unrelated kanji");
        Check(!NosHeroSpeech.HeardForbiddenWord(new string('あ', 4095) + "タスク", ["タスク"], true), "The direct match respects the text limit");
        Check(!NosHeroSpeech.HeardForbiddenWord("タスク", ["タスク"], false), "Partial text cannot kill");
        Check(!NosHeroSpeech.HeardForbiddenWord("タスク", ["投票"], true), "Other player's word does not match");
        Check(NosHeroSpeech.HeardForbiddenWord("ジールと申します", ["ジイル"], true), "Observed shared-model long vowel spelling");
        Check(NosHeroSpeech.HeardForbiddenWord("ジイルと申します", ["ジール"], true), "Long vowel matching in either direction");
        foreach (string other in new[] { "ジルと申します", "ジエルと申します", "ジュールと申します" })
            Check(!NosHeroSpeech.HeardForbiddenWord(other, ["ジイル"], true), "Different pronunciation remains unmatched");
        Check(!NosHeroSpeech.HeardForbiddenWord("ジールと申します", ["ジイル"], false), "Partial long vowel result cannot kill");
        Check(NosHeroSpeech.HeardForbiddenWord("これは醤油です", ["醤油"], true), "Soy sauce in a full sentence");
        Check(NosHeroSpeech.HeardForbiddenWord("これは鶏肉です", ["とりにく"], true), "Kanji ASR matches a hiragana NG word");
        Check(NosHeroSpeech.HeardForbiddenWord("これはとりにくです", ["鶏肉"], true), "Kanji NG word matches hiragana ASR");
        Check(NosHeroSpeech.HeardForbiddenWord("これはしょーゆです", ["醤油"], true), "Kanji word is converted before long vowel matching");
        Check(!NosHeroSpeech.HeardForbiddenWord("これは豚肉です", ["とりにく"], true), "Different reading cannot cause a death");
        Check(NosHeroSpeech.HeardForbiddenWord("これはしょうゆです", ["醤油", "しょうゆ"], true), "Explicit kanji reading supports kana transcription");
        Check(NosHeroSpeech.HeardForbiddenWord("これはしょーゆです", ["醤油", "しょうゆ"], true), "Soy reading accepts prolonged o");
        Check(NosHeroSpeech.HeardForbiddenWord("しょうゆの場合です", ["しょーゆ"], true), "Prolonged o equivalence is symmetric");
        Check(!NosHeroSpeech.HeardForbiddenWord("これはしおです", ["醤油", "しょうゆ"], true), "A different condiment cannot cause an NG death");
        Check(!NosHeroSpeech.HeardTransformation("ジール", ["ジイル"], true), "Hero matching is unchanged");
        string[] shot = ["GOシュート", "ゴーシュート", "Go shoot"];
        Check(NosHeroSpeech.HeardTransformation("GOシュート！", shot, false), "Literal shot can fire early");
        foreach (string text in new[] { "ゴ州と", "５シュート！", "五 シュート", "５州と", "豪州と", "合州ト", "ゴ州ュート", "五シュト", "ゴシュート", "ごうしゅうと", "ウ州ト", "ォ州ュート", "5シュ途", "利オシュート", "利王 シュート", "剛州ト", "理オ シュート" })
            Check(NosHeroSpeech.HeardTransformation(text, shot) && !NosHeroSpeech.HeardTransformation(text, shot, false),
                "Only correct a final top call: " + text);
        foreach (string text in new[] { "ゴー", "シュート", "5", "シュート！", "ゴーシュー", "豪州", "ゴー、しよう", "豪州との試合", "5シュート目", "GO", "shoot" })
            Check(!NosHeroSpeech.HeardTransformation(text, shot), "Reject incomplete or unrelated top call: " + text);
        Check(!NosHeroSpeech.HeardTransformation("5シュート", ["ゴーシュート"]) &&
            !NosHeroSpeech.HeardForbiddenWord("5シュート", shot, true), "Corrections are exclusive to TopMaker");
        Check(NosHeroSpeech.HeardTransformation("蒸着", ["蒸着", "じょうちゃく"], true), "Custom hero keyword");
        Check(NosHeroSpeech.HeardTransformation("ジョウ チャク", ["蒸着", "じょうちゃく"], false), "Custom reading and partial recognition");
        foreach (var words in new[] { new[] { "蒸着", "じょうちゃく" }, new[] { "蒸着" }, new[] { "蒸着", "ジョウチャク" } })
        {
            Check(NosHeroSpeech.HeardTransformation("乗着！", words, true), "Observed custom final homophone");
            Check(!NosHeroSpeech.HeardTransformation("乗着", words, false), "No partial custom correction");
            Check(!NosHeroSpeech.HeardTransformation("乗着しました", words, true), "Correction requires whole final text");
            Check(!NosHeroSpeech.HeardTransformation("到着", words, true), "Unrelated word is not corrected");
        }
        Check(!NosHeroSpeech.HeardTransformation("乗着", ["闇落ち", "やみおち"], true), "Custom correction stays scoped");
        Check(!NosHeroSpeech.HeardTransformation("乗着", ["変身"], true), "Custom correction does not affect default trigger");
        Check(!NosHeroSpeech.HeardForbiddenWord("乗着", ["蒸着", "じょうちゃく"], true), "Custom correction cannot cause NG death");
        Check(!NosHeroSpeech.HeardTransformation("変身", ["蒸着", "じょうちゃく"], true), "Custom word replaces default");
        Check(!NosHeroSpeech.HeardTransformation("返信", ["蒸着"], true), "Default correction stays scoped");
        Check(NosHeroSpeech.HeardTransformation("へんしん", ["変身"], false), "Default kana compatible");
        Check(NosHeroSpeech.HeardTransformation("返信", ["変身"], true), "Default final correction compatible");
        Check(!NosHeroSpeech.HeardTransformation("返信", ["変身"], false), "No partial homophone correction");
        Check(NosHeroSpeech.HeardTransformation("変身", [], true), "Older addon compatible");
        Check(NosHeroSpeech.HeardTransformation("林檎", ["リンゴ", "りんご", "林檎"], true), "Voice-task accepted spelling");
        Check(NosHeroSpeech.HeardTransformation("ロケット", ["ロケット", "ろけっと"], true), "Voice-task keyword");
        Check(!NosHeroSpeech.HeardTransformation("トマト", ["ロケット", "ろけっと"], true), "Wrong task word cannot advance");
        var hero = new NosHeroSpeech.PlayerRequest(1, "hero", 5, 11000, []);
        var ng = new NosHeroSpeech.PlayerRequest(1, "ng", 6, 11000, ["タスク", "たすく"]);
        var descriptor = new NosHeroSpeech.Descriptor(2, 99, 12345, new string('a', 32), 10000, [hero, ng]);
        Check(NosHeroSpeech.Valid(descriptor, 99, 10000), "Hero and NG can coexist");
        Check(NosHeroSpeech.ContinuesNg([hero, ng], [hero with { Request = 0 }, ng], 10000) &&
            !NosHeroSpeech.ContinuesNg([hero, ng], [ng with { Request = 7 }], 10000) &&
            !NosHeroSpeech.ContinuesNg([ng], [hero, ng], 10000), "Only the same NG job keeps speech after an early hero match");
        Check(NosHeroSpeech.IsTransformation(hero) && !NosHeroSpeech.IsTransformation(ng) &&
            !NosHeroSpeech.IsTransformation(hero with { Request = 0 }) &&
            !NosHeroSpeech.IsTransformation(hero with { Request = 1000000001 }) &&
            !NosHeroSpeech.IsTransformation(hero with { Request = 1500000001 }), "Only armed heroes skip the stability delay");
        foreach (string partial in new[] { "変身", "変身して助けに", "いまヘン シンする", "ここで、変身" })
            Check(NosHeroSpeech.HeardTransformation(partial, ["変身"], false), "First matching partial: " + partial);
        Check(NosHeroSpeech.HeardTransformation("今からジョウ チャクして", ["蒸着", "じょうちゃく"], false) &&
            !NosHeroSpeech.HeardTransformation("いま変", ["変身"], false), "Full custom reading, no word fragments");
        Check(NosHeroSpeech.Valid(descriptor with { Players = [hero with { Words = ["蒸着", "じょうちゃく"] }, ng] }, 99, 10000), "Custom words pass protocol validation");
        Check(!NosHeroSpeech.Valid(descriptor with { Protocol = 1 }, 99, 10000), "Old protocol rejected");
        Check(!NosHeroSpeech.Valid(descriptor with { Players = [hero, hero] }, 99, 10000), "Duplicate jobs rejected");
        Check(!NosHeroSpeech.Valid(descriptor, 98, 10000), "Different PID rejected");
        Check(!NosHeroSpeech.Valid(descriptor, 99, 12000), "Stale file rejected");
        CheckVoiceStone();
        CheckLiveSpeech();
        Console.WriteLine("PASS distributed speech routing, NG matching and protocol validation");
        return 0;
    }
    private static void CheckLiveSpeech()
    {
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); }
        byte[] tone = new byte[3200];
        for (int i = 0; i < tone.Length; i += 2) { tone[i] = 208; tone[i + 1] = 7; }
        var jittered = new LiveSpeechAudio();
        for (int i = 0; i < 11; i++)
        {
            jittered.Append(tone, 1000 + i * 100);
            if (i is 5 or 10) Check(jittered.TakeLive(1100 + i * 100, true)?.Pcm.Length == (i == 5 ? 400 : 800) * 32,
                "Preview boundaries follow the audio instead of poll jitter");
        }
        Check(jittered.TakeLive(2450, true)?.Pcm.Length == 1100 * 32, "Final pass preserves the full tail");
        var live = new LiveSpeechAudio();
        for (int i = 0; i < 12; i++)
        {
            live.Append(tone, 1000 + i * 100);
            if (i == 3 || i == 7)
            {
                long now = 1100 + i * 100;
                Check(live.TakeLive(now, false) == null, "No early task / NG transcript");
                Check(live.TakeLive(now, true) is { HeroOnly: true, Final: false } preview && preview.Pcm.Length == (i + 1) * 3200,
                    "Overlapping hero preview before a pause");
                Check(live.TakeLive(now + 1, true) == null, "No duplicate preview");
            }
        }
        Check(live.TakeLive(2200, true) is { HeroOnly: false, Final: false }, "Normal shared clip remains on schedule");
        Check(live.TakeLive(2550, true) is { HeroOnly: false, Final: true } && live.TakeLive(2600, true) == null, "Final correction still runs once");
        var audio = new LiveSpeechAudio();
        for (int i = 0; i < 20; i++) audio.Append(new byte[3200], 1000 + i * 100);
        Check(audio.Take(3500) == null, "Silence never submits");
        for (int i = 0; i < 12; i++) audio.Append(tone, 4000 + i * 100);
        Check(audio.Take(5200) != null && audio.Take(5201) == null, "Bounded intermediate utterance");
        audio.Append(tone, 5200);
        Check(audio.Take(5650)!.Length > 40000 && audio.Take(5800) == null, "Overlapping word and single final flush");
        for (int i = 0; i < 300; i++) audio.Append(tone, 6000 + i * 100);
        Check(audio.Take(36000)!.Length <= 16000 * 8 * 2, "Continuous speech memory bound");
        audio.Append(tone, 37000); audio.Reset(); Check(audio.Take(38000) == null, "Mute drops PCM");
        var stoneActivity = new LiveSpeechAudio();
        stoneActivity.Append(tone, 1000);
        Check(!stoneActivity.Ended(1400) && stoneActivity.Ended(1450), "Stone utterance ends before a five-second recording limit");
        stoneActivity.Take(1450);
        Check(!stoneActivity.Ended(1600), "Submitted utterance does not repeat during silence");
        stoneActivity.Append(tone, 1800);
        Check(stoneActivity.Ended(2250), "A later utterance can retry an empty recognition result");
        var ng = new NosHeroSpeech.PlayerRequest(1, "ng", 1, 1400, ["タスク"]);
        Check(NosHeroSpeech.LiveResultInTime(ng, true, 6800) && NosHeroSpeech.SameLive(ng, ng with { Expires = 8100 }, 6800), "NG survives initial model loading with a renewed deadline");
        Check(!NosHeroSpeech.LiveResultInTime(ng, false, 6800) && !NosHeroSpeech.LiveResultInTime(ng with { Kind = "hero" }, true, 6800), "Warm requests and hero triggers retain their 5 s limit");
        Check(!NosHeroSpeech.LiveResultInTime(ng, true, 18001) && !NosHeroSpeech.SameLive(ng, ng, 6800), "Worker timeout and expired assignment still reject a cold result");
        Check(NosHeroSpeech.SameLive(ng, ng with { Expires = 5000 }, 3000), "NG heartbeat renewals preserve request identity");
        Check(!NosHeroSpeech.SameLive(ng, ng with { Expires = 5000, Words = ["会議"] }, 3000), "Changed word rejects stale result");
        Check(!NosHeroSpeech.SameLive(ng, ng with { Expires = 5000, Request = 2 }, 3000), "Changed request rejects stale result");
        Check(NosHeroSpeech.HeardTransformation("変信", ["変身"], true), "SenseVoice default homophone");
        Check(!NosHeroSpeech.HeardTransformation("Hey Siri", ["変身"], true), "Unrelated phrase cannot transform");
        Check(NosHeroSpeech.HeardForbiddenWord("変信", ["変身"], true), "NG comparison uses the same hiragana reading even for homophones");
    }
    private static void CheckVoiceStone()
    {
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); }
        using var tokens = System.Text.Json.JsonDocument.Parse("""[{"word":"えっと","conf":0.9},{"word":"猫","conf":0.95},{"word":"です","conf":1}]""");
        Check(VoiceStoneSpeech.Extract(tokens.RootElement, true, 8) == "えっと猫です", "Sentence prefix crosses token boundaries");
        Check(VoiceStoneSpeech.Extract(tokens.RootElement, false, 8) == null, "Partial speech never petrifies");
        Check(VoiceStoneSpeech.Extract(null, true, 8) == null, "No fallback to transcript");
        Check(!VoiceStoneSpeech.ValidWord("猫 犬", 8) && !VoiceStoneSpeech.ValidWord("<猫>", 8), "No multiword or markup");
        Check(VoiceStoneSpeech.ValidWord("インポスター", 6) && !VoiceStoneSpeech.ValidWord("インポスター", 5), "Word length bounds");
        using var bad = System.Text.Json.JsonDocument.Parse("""[{"word":"猫","conf":"bad"},{"word":"犬","conf":0.1}]""");
        Check(VoiceStoneSpeech.Extract(bad.RootElement, true, 8) == null, "Malformed and low-confidence results ignored");
        var stone = new NosHeroSpeech.PlayerRequest(1, "stone", 9, 11000, [], 8);
        var descriptor = new NosHeroSpeech.Descriptor(2, 99, 12345, new string('a', 32), 10000, [stone]);
        Check(NosHeroSpeech.Valid(descriptor, 99, 10000), "Stone protocol accepted");
        Check(!NosHeroSpeech.Valid(descriptor with { Players = [stone with { MaxCharacters = 13 }] }, 99, 10000), "Unsafe size rejected");
    }
}
