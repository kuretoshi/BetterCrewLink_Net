namespace TanukiBCL.VoiceProbe;

// Cheap scheduling gate only; Silero VAD validates every submitted utterance.
internal sealed class LiveSpeechAudio(bool captions = false)
{
    private readonly Queue<(long At, byte[] Pcm)> chunks = new();
    private long started, voiced, submitted, lastAt;
    private bool dirty;
    public void Append(byte[] pcm, long at)
    {
        if (pcm.Length is 0 or > 32000 || pcm.Length % 2 != 0) return;
        if (lastAt > 0 && at - lastAt > 500) Reset();
        lastAt = at;
        long end = at + pcm.Length / 32;
        double energy = 0;
        for (int i = 0; i < pcm.Length; i += 2) { double value = (short)(pcm[i] | pcm[i + 1] << 8) / 32768.0; energy += value * value; }
        chunks.Enqueue((at, pcm));
        while (chunks.Count > 0 && chunks.Peek().At + chunks.Peek().Pcm.Length / 32 <= end - 8000) chunks.Dequeue();
        if (energy / (pcm.Length / 2) >= 0.000001) { if (started == 0) started = at; voiced = end; dirty = true; }
        if (started == 0) while (chunks.Count > 0 && chunks.Peek().At <= end - 300) chunks.Dequeue();
    }
    public bool Ended(long now)
    {
        if (started == 0 || now - started < 150) return false;
        if (!captions) return dirty && now - voiced >= 350;
        return now - voiced >= 360 || now - started >= 7500 || (now - started >= 3500 && now - voiced >= 120);
    }
    public byte[]? Take(long now)
    {
        bool ended = Ended(now);
        if (started == 0 || now - started < 150) return null;
        if (!ended && (!dirty || now - Math.Max(started, submitted) < (captions ? 1150 : 1200))) return null;
        if (!dirty) { Reset(); return null; } // The last preview already contains all voiced samples.
        byte[] pcm = chunks.SelectMany(c => c.Pcm).ToArray();
        submitted = now; dirty = false;
        if (ended) Reset();
        return pcm.Length >= 3200 ? pcm : null;
    }
    public void Reset() { chunks.Clear(); started = voiced = submitted = lastAt = 0; dirty = false; }
}
