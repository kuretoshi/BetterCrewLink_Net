namespace TanukiBCL.VoiceProbe;

// Cheap scheduling gate only; Silero VAD validates every submitted utterance.
internal sealed class LiveSpeechAudio(bool captions = false)
{
    private readonly Queue<(long At, byte[] Pcm)> chunks = new();
    private long started, voiced, submitted, lastAt;
    private int pendingBytes;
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
        pendingBytes = started == 0 ? chunks.Sum(c => c.Pcm.Length) : pendingBytes + pcm.Length;
    }
    public bool Ended(long now)
    {
        if (started == 0 || now - started < 150) return false;
        if (!captions) return dirty && now - voiced >= 350;
        return now - voiced >= 360 || now - started >= 7500 || (now - started >= 3500 && now - voiced >= 120);
    }
    public byte[]? Take(long now) => TakeLive(now, false)?.Pcm;
    public (byte[] Pcm, bool HeroOnly, bool Final)? TakeLive(long now, bool transform)
    {
        bool ended = Ended(now);
        if (started == 0 || now - started < 150) return null;
        // Extra hero previews do not advance the regular NG / task submission clock.
        bool heroOnly = !ended && now - Math.Max(started, submitted) < (captions ? 1150 : 1200);
        const int stepBytes = 400 * 32; // 400 ms at 16 kHz mono, independent of poll jitter.
        if (heroOnly && (!transform || pendingBytes < stepBytes)) return null;
        if (!ended && !dirty) return null;
        if (!dirty) { Reset(); return null; } // The last preview already contains all voiced samples.
        pendingBytes = heroOnly ? pendingBytes % stepBytes : 0;
        var samples = chunks.SelectMany(c => c.Pcm);
        if (pendingBytes > 0) samples = samples.Take(chunks.Sum(c => c.Pcm.Length) - pendingBytes);
        byte[] pcm = samples.ToArray();
        if (!heroOnly) submitted = now;
        dirty = transform; // A pause still gets a final pass after the last preview.
        if (ended) Reset();
        return pcm.Length >= 3200 ? (pcm, heroOnly, ended) : null;
    }
    public void Reset() { chunks.Clear(); started = voiced = submitted = lastAt = 0; pendingBytes = 0; dirty = false; }
}
