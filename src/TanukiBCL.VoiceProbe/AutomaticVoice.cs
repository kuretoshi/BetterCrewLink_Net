namespace TanukiBCL.VoiceProbe;

// Per-listener channel state. Analyse 40 ms of speech at approximately 8 kHz.
// The live chain and microphone preview share the existing phase vocoder.
internal sealed class AutomaticVoice
{
    private static readonly double[] Reference = [.14, .17, .18, .15, .105, .065, .055, .045, .035, .03, .025];
    private readonly Band[] bands;
    private readonly int stride;
    private readonly double analysisRate, lowpass, gainStep;
    private readonly double[] window;
    private int cursor, skip, profiles;
    private double smooth, fundamental, mix;
    internal double Ratio { get; private set; } = 1;

    internal AutomaticVoice(int rate)
    {
        stride = Math.Max(1, (int)Math.Round(rate / 8000d));
        analysisRate = (double)rate / stride;
        lowpass = 1 - Math.Exp(-2 * Math.PI * 850 / rate);
        gainStep = 1 - Math.Exp(-1 / (rate * .045));
        window = new double[(int)Math.Ceiling(analysisRate * .04)];
        int[] centers = [220, 440, 660, 880, 1100, 1350, 1650, 2020, 2490, 3030, 3700];
        bands = centers.Select(center => new Band(center, rate)).ToArray();
    }

    internal void Process(SourceFilterDsp pitch, float[] samples, int frames, double strength)
    {
        for (int offset = 0; offset < frames;)
        {
            int count = Math.Min(frames - offset, (window.Length - cursor) * stride - skip);
            for (int i = offset; i < offset + count; i++) Observe(samples[i]);
            pitch.SetParameters(Ratio, 1, 0);
            pitch.Process(samples, offset, count);
            for (int i = offset; i < offset + count; i++) samples[i] = Match(samples[i], strength / 100);
            if (cursor == window.Length) Analyse();
            offset += count;
        }
    }

    private void Observe(float sample)
    {
        smooth += lowpass * ((float.IsFinite(sample) ? sample : 0) - smooth);
        if (++skip != stride) return;
        skip = 0;
        window[cursor++] = smooth;
    }

    private float Match(float sample, double strength)
    {
        mix += gainStep * (strength - mix);
        double change = 0;
        foreach (var band in bands) change += band.Filter(sample, gainStep);
        return (float)(sample + mix * change);
    }

    private double Detect()
    {
        double mean = window.Average();
        for (int i = 0; i < window.Length; i++) window[i] -= mean;
        double best = .72;
        int peak = 0;
        for (int lag = (int)(analysisRate / 380); lag <= (int)Math.Ceiling(analysisRate / 70); lag++)
        {
            double cross = 0, power = 0;
            for (int j = lag; j < window.Length; j++)
            {
                double a = window[j], b = window[j - lag];
                cross += 2 * a * b;
                power += a * a + b * b;
            }
            var score = power < 1e-6 * window.Length ? 0 : cross / power;
            if (score > best) { best = score; peak = lag; }
            if (peak != 0 && best > .9 && score < best - .05) break;
        }
        return peak == 0 ? 0 : analysisRate / peak;
    }

    private void Analyse()
    {
        cursor = 0;
        var hz = Detect();
        if (hz > 0)
        {
            fundamental = fundamental == 0 ? hz : fundamental + .15 * (hz - fundamental);
            Ratio = Math.Clamp(220 / fundamental, .6, 2);
        }
        var total = bands.Sum(b => b.Power);
        if (hz != 0 && total > 1e-6)
        {
            profiles = Math.Min(12, profiles + 1);
            for (int i = 0; i < bands.Length; i++) bands[i].Learn(Reference[i], total, profiles);
        }
        foreach (var band in bands) band.Power = 0;
    }

    private sealed class Band
    {
        private readonly double b, a1, a2;
        private double z1, z2, gain, target, average;
        public double Power;
        public Band(double center, int rate)
        {
            var w = 2 * Math.PI * Math.Min(center, rate * .45) / rate;
            var alpha = Math.Sin(w) / (2 * Math.Min(8, center / 120));
            b = alpha / (1 + alpha);
            a1 = 2 * Math.Cos(w) / (1 + alpha);
            a2 = (alpha - 1) / (1 + alpha);
        }
        public double Filter(double x, double step)
        {
            double y = b * x + z1;
            z1 = a1 * y + z2;
            z2 = a2 * y - b * x;
            Power += y * y;
            gain += step * (target - gain);
            return y * gain;
        }
        public void Learn(double reference, double total, int count)
        {
            average += (Power / total - average) / count;
            target = Math.Clamp(Math.Pow(reference / Math.Max(.003, average), .6), .4, 2.4) - 1;
        }
    }
}
