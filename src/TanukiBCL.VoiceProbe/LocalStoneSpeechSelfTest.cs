using NAudio.Wave;
namespace TanukiBCL.VoiceProbe;
internal static class LocalStoneSpeechSelfTest
{
    public static async Task<int> Run()
    {
        string[] directories = ["runtime", "System32"];
        if (VcRuntime.HasFiles(directories, _ => false) ||
            VcRuntime.HasFiles(directories, p => Path.GetFileName(p) != "msvcp140_1.dll") ||
            !VcRuntime.HasFiles(directories, p => p.StartsWith("System32")) ||
            !VcRuntime.HasFiles(directories, p => p.StartsWith("runtime")) ||
            VcRuntime.SetupUrl(false) != VcRuntime.DownloadPage || VcRuntime.SetupUrl(true) != VcRuntime.ModelInstaller)
            throw new Exception("Shared speech prerequisite detection or download routing failed");
        LocalStoneSpeech.RefreshStatus();
        if (!LocalStoneSpeech.Available) throw new InvalidOperationException("Prepare the shared speech cache first");
        if (await JapaneseSpeech.Model == LocalStoneSpeech.Root)
        {
            using var graph = File.OpenRead(Path.Combine(LocalStoneSpeech.Root, "sensevoice", "model.int8.onnx"));
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(graph)) != "4D6896718CA71263DAEAAA3F62B3B3191652DF73C4498DF789A5E7C2066CD462")
                throw new Exception("Japanese adaptation not active");
        }
        if (new CaptionOptions().MaxSpeakers != 3 || new CaptionOptions(MaxSpeakers: 0).Normalize().MaxSpeakers != 1 ||
            new CaptionOptions(MaxSpeakers: 21).Normalize().MaxSpeakers != 20) throw new Exception("Caption speaker bounds");
        var audio = new LiveSpeechAudio(captions: true);
        for (int i = 0; i < 36; ++i) audio.Append(Enumerable.Repeat((byte)5, 3200).ToArray(), 1000 + i * 100);
        if (audio.Ended(4719) || !audio.Ended(4720) || audio.Take(4720)?.Length != 36 * 3200 || audio.Take(4800) != null)
            throw new Exception("Caption phrase boundary");
        string preference=Path.Combine(LocalStoneSpeech.Root,"preferences.json");
        byte[]? previous=File.Exists(preference)?File.ReadAllBytes(preference):null;
        bool changePreference = !LocalStoneSpeech.Enabled;
        try
        {
            if (changePreference && !LocalStoneSpeech.Save(true)) throw new Exception("Local preference");
            string corpus=Path.Combine(Path.GetDirectoryName(LocalStoneSpeech.Root)!,"evaluation");
            foreach (var (file,word) in new[] {("Microsoft_Haruka_Desktop-0.wav","インポスター"),("Microsoft_Haruka_Desktop-2.wav","クルーメイト")})
            {
                using var wave=new WaveFileReader(Path.Combine(corpus,file));
                using var pcm=new MemoryStream();wave.CopyTo(pcm);
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(18));
                string? result=await LocalStoneSpeech.Transcribe(pcm.ToArray(),8,timeout.Token);
                if (string.IsNullOrWhiteSpace(await LocalStoneSpeech.TranscribeCaption(pcm.ToArray(), timeout.Token))) throw new Exception("Empty Japanese caption");
                if (result!=word) throw new Exception("Native local word recognition failed");
            }
            LocalStoneSpeech.Close();
            if (LocalStoneSpeech.IsWarm) throw new Exception("Closed speech worker is still warm");
            foreach (var (file,kind,words) in new[] { ("Microsoft_Haruka_Desktop-5.wav","ng",new[]{"インポスター"}), ("Microsoft_Haruka_Desktop-6.wav","hero",new[]{"変身"}), ("Microsoft_Haruka_Desktop-3.wav","ng",new[]{"タスク"}) })
            {
                using var wave = new WaveFileReader(Path.Combine(corpus,file));
                using var pcm = new MemoryStream(); wave.CopyTo(pcm);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                string? text = await LocalStoneSpeech.TranscribeText(pcm.ToArray(),timeout.Token);
                if (!LocalStoneSpeech.IsWarm) throw new Exception("First speech recognition did not warm the shared model");
                if (text == null || !(kind == "hero" ? NosHeroSpeech.HeardTransformation(text,words,true) : NosHeroSpeech.HeardForbiddenWord(text,words,true))) throw new Exception("Shared full-transcript hero/NG recognition failed");
            }
            LocalStoneSpeech.Close();
            Console.WriteLine("PASS .NET local SenseVoice: shared worker, Japanese role words, no API, bounded timeout and cleanup");return 0;
        }
        finally
        {
            LocalStoneSpeech.Close();
            if (changePreference)
            {
                if (previous == null) File.Delete(preference);
                else File.WriteAllBytes(preference, previous);
            }
        }
    }
}
