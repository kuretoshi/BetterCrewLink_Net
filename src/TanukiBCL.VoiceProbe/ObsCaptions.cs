using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TanukiBCL.VoiceProbe;

public sealed record CaptionOptions(bool Enabled = false, bool Peers = true, bool Names = true,
    bool PlayerColors = true, string Color = "#202020", string Font = "", int Size = 0,
    int Outlines = 1, string Inner = "#ffffff", string Outer = "#000000", string Third = "#ffffff",
    int InnerWidth = 0, int OuterWidth = 0, int ThirdWidth = 0, string Source = "", int MaxSpeakers = 3)
{
    public CaptionOptions Normalize() => this with
    {
        Color = ColorOr(Color, "#202020"), Inner = ColorOr(Inner, "#ffffff"),
        Outer = ColorOr(Outer, "#000000"), Third = ColorOr(Third, "#ffffff"),
        MaxSpeakers = Math.Clamp(MaxSpeakers, 1, 20),
        Size = Math.Clamp(Size, 0, 160), Outlines = Math.Clamp(Outlines, 1, 3),
        InnerWidth = Math.Clamp(InnerWidth, 0, 20), OuterWidth = Math.Clamp(OuterWidth, 0, 20),
        ThirdWidth = Math.Clamp(ThirdWidth, 0, 20), Font = Font is { Length: <= 180 } ? Font.Trim() : "",
        Source = Source is { Length: <= 100 } ? Source : "",
    };

    private static string ColorOr(string? value, string fallback) =>
        value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0
            ? value.ToLowerInvariant() : fallback;
}

internal sealed class ObsCaptions : IDisposable
{
    private sealed record Speaker(string Name, string? Color);
    private sealed record Line(Speaker Speaker, string Text, long Until);
    private readonly object gate = new();
    private readonly Dictionary<(int Id, int Client), (LiveSpeechAudio Capture, Speaker Speaker)> audio = new();
    private readonly Dictionary<(int Id, int Client), Line> lines = new();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? recognition;
    private Task? inference;
    private TcpListener? server;
    private CaptionOptions options = new();
    private volatile bool enabled;
    private string path = "";
    private int port;
    internal bool Enabled => enabled;
    public string Url => port > 0 ? $"http://127.0.0.1:{port}{path}" : "";

    public string Reserve(string saved)
    {
        lock (gate) { Open(saved); return Url; }
    }

    public void Configure(CaptionOptions value)
    {
        lock (gate)
        {
            if (value.Peers != options.Peers || !value.Enabled) Clear();
            options = value.Normalize();
            if (value.Enabled || value.Source.Length > 0) Open(value.Source);
            enabled = value.Enabled && port > 0;
            if (enabled && recognition is null)
            {
                recognition = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                _ = Run(recognition.Token);
            }
            if (!enabled && recognition is not null)
            {
                recognition.Cancel();
                recognition.Dispose();
                recognition = null;
                LocalStoneSpeech.Close();
            }
        }
    }

    public void Push(int id, int client, string name, string? color, ReadOnlySpan<short> pcm, int channels)
    {
        if (!enabled || pcm.Length < 3 * channels || pcm.Length > 4800 * channels) return;
        lock (gate)
        {
            if (!enabled || (channels == 2 && !options.Peers)) return;
            var key = (id, client);
            if (!audio.TryGetValue(key, out var entry))
            {
                if (audio.Count >= 20) return;
                entry = (new LiveSpeechAudio(captions: true), new Speaker(name, color));
            }
            var reduced = new byte[pcm.Length / (3 * channels) * 2];
            for (int output = 0, i = 0; output < reduced.Length; output += 2, i += 3 * channels)
            {
                int total = 0;
                for (int n = 0; n < 3 * channels; n++) total += pcm[i + n];
                BinaryPrimitives.WriteInt16LittleEndian(reduced.AsSpan(output), (short)(total / (3 * channels)));
            }
            entry.Capture.Append(reduced, Environment.TickCount64);
            audio[key] = (entry.Capture, new Speaker(name, color));
        }
    }

    public void Reset(int id, int client)
    {
        if (!enabled) return;
        lock (gate) audio.Remove((id, client));
    }

    public void Clear()
    {
        lock (gate) { audio.Clear(); lines.Clear(); }
    }

    private async Task Run(CancellationToken token)
    {
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(65));
        try
        {
            while (await tick.WaitForNextTickAsync(token))
            {
                lock (gate)
                {
                    if (token.IsCancellationRequested || inference is { IsCompleted: false }) continue;
                    var now = Environment.TickCount64;
                    foreach (var key in lines.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToArray())
                        lines.Remove(key);
                    foreach (var entry in audio.OrderByDescending(pair => pair.Value.Capture.Ended(now)))
                    {
                        if (entry.Value.Capture.Take(now) is not { } pcm) continue;
                        inference = Task.Run(async () =>
                        {
                            var text = await LocalStoneSpeech.TranscribeCaption(pcm, token);
                            if (string.IsNullOrWhiteSpace(text)) return;
                            lock (gate)
                            {
                                if (token.IsCancellationRequested || !audio.TryGetValue(entry.Key, out var current) ||
                                    !ReferenceEquals(current.Capture, entry.Value.Capture)) return;
                                lines[entry.Key] = new Line(entry.Value.Speaker, text.Trim(),
                                    Environment.TickCount64 + 5000);
                            }
                        });
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Open(string saved)
    {
        if (server is not null) return;
        var valid = Uri.TryCreate(saved, UriKind.Absolute, out var uri) &&
            uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port >= 1024 &&
            uri.AbsolutePath.Length == 41 && uri.AbsolutePath.AsSpan(1).IndexOfAnyExcept("0123456789abcdef") < 0;
        var next = new TcpListener(IPAddress.Loopback, valid ? uri!.Port : 0);
        try { next.Start(8); }
        catch (SocketException)
        {
            next.Stop();
            next = new TcpListener(IPAddress.Loopback, 0);
            try { next.Start(8); } catch (SocketException) { return; }
        }
        server = next;
        port = ((IPEndPoint)next.LocalEndpoint).Port;
        path = valid ? uri!.AbsolutePath : "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        _ = Serve(next, lifetime.Token);
    }

    private async Task Serve(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(2));
                await Respond(client.GetStream(), request.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        }
    }

    private async Task Respond(NetworkStream stream, CancellationToken token)
    {
        const string safeHeaders = "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n";
        var bytes = new byte[8192];
        var length = 0;
        var end = -1;
        while (length < bytes.Length && end < 0)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(length), token);
            if (count == 0) return;
            length += count;
            end = bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
        }
        if (end < 0) return;
        var fields = Encoding.ASCII.GetString(bytes, 0, end).Split("\r\n");
        var request = fields[0].Split(' ');
        var host = fields.Skip(1).Where(row => row.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (request.Length != 3 || request[0] != "GET" || host.Length != 1 ||
            host[0][5..].Trim() != $"127.0.0.1:{port}") return;
        string body, type, status = "200 OK";
        if (request[1] == path) { body = Page; type = "text/html"; }
        else if (request[1] == path + "/captions") { body = State(); type = "application/json"; }
        else { status = "404 Not Found"; type = "text/plain"; body = ""; }
        var headers = $"HTTP/1.1 {status}\r\n{safeHeaders}Connection: close\r\nContent-Type: {type}; charset=utf-8\r\n" +
            "Content-Security-Policy: default-src 'none'; connect-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(headers + body), token);
    }

    private string State()
    {
        lock (gate)
        {
            var visible = lines.Values.Where(line => line.Until > Environment.TickCount64)
                .OrderByDescending(line => line.Until).Take(options.MaxSpeakers).Reverse().Select(line => new
                {
                    name = options.Names ? line.Speaker.Name : "",
                    text = line.Text,
                    color = options.PlayerColors ? line.Speaker.Color : null,
                });
            return JsonSerializer.Serialize(new
            {
                lines = visible, textColor = options.Color, fontFamily = options.Font, fontSize = options.Size,
                outlineColors = new[] { options.Inner, options.Outer, options.Third }.Take(options.Outlines),
                outlineWidths = new[] { options.InnerWidth, options.OuterWidth, options.ThirdWidth }.Take(options.Outlines),
            });
        }
    }

    private static readonly string Page = LoadPage();
    private static string LoadPage()
    {
        using var resource = typeof(ObsCaptions).Assembly.GetManifestResourceStream("TanukiBCL.VoiceProbe.Assets.ObsCaptions.html")!;
        using var reader = new StreamReader(resource, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        Configure(new CaptionOptions());
        lifetime.Cancel();
        server?.Stop();
        lifetime.Dispose();
    }
}
