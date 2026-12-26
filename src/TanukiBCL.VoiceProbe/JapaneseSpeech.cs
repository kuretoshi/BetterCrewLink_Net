using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TanukiBCL.VoiceProbe;

// Both roles and captions keep using the same local worker. Only its model directory changes.
internal static class JapaneseSpeech
{
    private const string Graph = "sensevoice/model.int8.onnx";
    private const string GraphSha = "d5db4d0fed6b3f127a069b8705a215d519e47c093b39493948d4278521b6a1be";
    private static readonly (string Source, string Link, string Sha)[] Files =
    [
        (Graph, "sensevoice/shared.onnx", "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51"),
        ("sensevoice/tokens.txt", "sensevoice/tokens.txt", "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc"),
        ("silero_vad.onnx", "silero_vad.onnx", "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6")
    ];
    private static readonly Lazy<Task<string>> Prepared = new(() => Task.Run(() => Prepare(LocalStoneSpeech.Root)));
    internal static Task<string> Model => Prepared.Value;

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string link, string original, IntPtr attributes);

    private static bool Matches(string path, string digest)
    {
        using var file = File.OpenRead(path);
        return digest.Equals(Convert.ToHexString(SHA256.HashData(file)), StringComparison.OrdinalIgnoreCase);
    }

    private static void Install(string root, string dir)
    {
        var stage = dir + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(stage, "sensevoice"));
        try
        {
            foreach (var file in Files)
                if (!CreateHardLink(Path.Combine(stage, file.Link), Path.Combine(root, file.Source), IntPtr.Zero))
                    throw new IOException("Shared speech requires hard links");
            using var resource = typeof(JapaneseSpeech).Assembly.GetManifestResourceStream("Speech.ja-v1.gz")
                ?? throw new InvalidDataException("Missing Japanese speech graph");
            using var gzip = new GZipStream(resource, CompressionMode.Decompress);
            var path = Path.Combine(stage, Graph);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) gzip.CopyTo(output);
            if (!Matches(path, GraphSha)) throw new InvalidDataException("Invalid Japanese speech graph");
            File.WriteAllText(Path.Combine(stage, "ready.json"), JsonSerializer.Serialize(new { model = Files[0].Sha, graph = GraphSha }));
            try { Directory.Move(stage, dir); }
            catch (IOException) when (Directory.Exists(dir)) { } // Another client finished first.
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    internal static string Prepare(string root)
    {
        var dir = Path.GetFullPath(Path.Combine(root, "..", "..", "ObsCaptions", "ja-v1"));
        try
        {
            if (!Files.All(f => Matches(Path.Combine(root, f.Source), f.Sha))) return root;
            if (!Directory.Exists(dir)) Install(root, dir);
            return Matches(Path.Combine(dir, Graph), GraphSha) && Files.All(f => Matches(Path.Combine(dir, f.Link), f.Sha)) ? dir : root;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return root;
        }
    }
}
