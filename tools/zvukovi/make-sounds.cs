// Builds ClaudeChat\sounds\Limit.wav (a car crash with debris, under 3 s) and Question.wav (two
// soft wooden notes rising, like a question). 22.05 kHz, 16-bit stereo, fixed random seed, so the
// same file comes out every time. Written for csc of .NET Framework (C# 5).
//   csc /out:make-sounds.exe make-sounds.cs && make-sounds.exe <sounds folder>
using System;
using System.IO;

static class MakeSounds
{
    const int Rate = 22050; // half of CD rate: the mixer converts, and the highest glass at 8 kHz still fits
    static Random Rng = new Random(1976);

    static double Rand(double a, double b) { return a + (b - a) * Rng.NextDouble(); }
    static double Noise() { return Rng.NextDouble() * 2 - 1; }

    // Adds a mono signal at a stereo position (-1 left .. 1 right), equal-power.
    static void Mix(double[] l, double[] r, int start, double[] sig, double pan)
    {
        double a = (pan + 1) * Math.PI / 4, gl = Math.Cos(a), gr = Math.Sin(a);
        for (int i = 0; i < sig.Length; i++)
        {
            int k = start + i;
            if (k < 0 || k >= l.Length) continue;
            l[k] += sig[i] * gl; r[k] += sig[i] * gr;
        }
    }

    // A struck object: partials (frequency ratio, amplitude, decay in s), with a short attack.
    static double[] Strike(double f0, double[] ratios, double[] amps, double[] decays, double seconds, double gain)
    {
        int n = (int)(seconds * Rate);
        var s = new double[n];
        for (int p = 0; p < ratios.Length; p++)
        {
            double f = f0 * ratios[p], ph = Rand(0, 2 * Math.PI);
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / Rate;
                s[i] += amps[p] * Math.Exp(-t / decays[p]) * Math.Sin(2 * Math.PI * f * t + ph);
            }
        }
        int att = (int)(0.002 * Rate);
        for (int i = 0; i < n; i++) s[i] *= gain * Math.Min(1.0, (double)i / att);
        return s;
    }

    // Noise through a one-pole low-pass (cutoff in Hz; 0 = none), optionally only the highs, with decay.
    static double[] NoiseBurst(double seconds, double decay, double cutoff, bool highs, double gain, double grainy)
    {
        int n = (int)(seconds * Rate);
        var s = new double[n];
        double k = cutoff > 0 ? 1 - Math.Exp(-2 * Math.PI * cutoff / Rate) : 1, lp = 0, grain = 1;
        int grainLen = (int)(0.004 * Rate);
        for (int i = 0; i < n; i++)
        {
            if (grainy > 0 && i % grainLen == 0) grain = 1 - grainy * Rng.NextDouble();
            double x = Noise();
            lp += k * (x - lp);
            double v = highs ? x - lp : lp;
            double t = (double)i / Rate;
            s[i] = gain * grain * v * Math.Exp(-t / decay) * Math.Min(1.0, i / (0.001 * Rate));
        }
        return s;
    }

    static double[] Crash(out double[] right)
    {
        double total = 2.9;
        int n = (int)(total * Rate);
        var l = new double[n]; var r = new double[n];
        int hit = (int)(0.02 * Rate);

        // The blow: a low thump falling in pitch, crushed metal, the body ringing.
        int tn = (int)(0.6 * Rate); var thump = new double[tn]; double ph = 0;
        for (int i = 0; i < tn; i++)
        {
            double t = (double)i / Rate, f = 40 + 55 * Math.Exp(-t / 0.08);
            ph += 2 * Math.PI * f / Rate;
            thump[i] = 0.95 * Math.Exp(-t / 0.14) * Math.Sin(ph) * Math.Min(1.0, i / (0.002 * Rate));
        }
        Mix(l, r, hit, thump, 0);
        Mix(l, r, hit, NoiseBurst(0.5, 0.07, 2500, false, 0.9, 0), -0.15);
        Mix(l, r, hit + 13, NoiseBurst(0.5, 0.07, 2500, false, 0.9, 0), 0.15);
        Mix(l, r, hit, NoiseBurst(1.2, 0.33, 1800, false, 0.35, 0.85), -0.3); // metal crumpling
        Mix(l, r, hit + 40, NoiseBurst(1.2, 0.33, 1800, false, 0.35, 0.85), 0.3);
        Mix(l, r, hit, Strike(310, new[] { 1, 2.32, 3.86, 5.41, 7.13 }, new[] { 0.5, 0.35, 0.3, 0.2, 0.15 }, new[] { 0.6, 0.45, 0.3, 0.2, 0.15 }, 1.5, 0.35), -0.1);
        Mix(l, r, hit + 30, Strike(173, new[] { 1, 2.71, 4.3, 6.9 }, new[] { 0.5, 0.4, 0.25, 0.15 }, new[] { 0.5, 0.35, 0.2, 0.12 }, 1.2, 0.3), 0.25);

        // Glass: a hiss of shards and many short high pings, densest right after the blow.
        Mix(l, r, hit + (int)(0.03 * Rate), NoiseBurst(0.8, 0.16, 3000, true, 0.32, 0.6), 0.4);
        for (int g = 0; g < 70; g++)
        {
            double at = 0.03 + 0.45 * Math.Pow(Rng.NextDouble(), 2.2);
            double f = Rand(2600, 7500);
            var ping = Strike(f, new[] { 1, 1.47 }, new[] { 1, 0.4 }, new[] { Rand(0.012, 0.045), 0.02 }, 0.12, Rand(0.04, 0.13));
            Mix(l, r, hit + (int)(at * Rate), ping, Rand(-0.8, 0.8));
        }

        // Debris: pieces falling and bouncing, fewer and fewer.
        double tt = 0.35;
        while (true)
        {
            double rate = 14 * Math.Exp(-(tt - 0.35) / 0.8);
            tt += -Math.Log(1 - Rng.NextDouble()) / Math.Max(rate, 0.5);
            if (tt > total - 0.25) break;
            int at = (int)(tt * Rate);
            double kind = Rng.NextDouble(), fade = Math.Exp(-(tt - 0.35) / 1.4);
            double[] piece;
            if (kind < 0.45)
            {
                double f = Rand(900, 3800);
                piece = Strike(f, new[] { 1, 2.76, 5.4 }, new[] { 1, 0.5, 0.25 }, new[] { Rand(0.03, 0.09), 0.04, 0.02 }, 0.3, Rand(0.05, 0.16) * fade);
            }
            else if (kind < 0.75) piece = Strike(Rand(3800, 8000), new[] { 1.0 }, new[] { 1.0 }, new[] { Rand(0.01, 0.03) }, 0.1, Rand(0.03, 0.1) * fade);
            else piece = NoiseBurst(0.15, Rand(0.02, 0.05), 450, false, Rand(0.12, 0.25) * fade, 0);
            Mix(l, r, at, piece, Rand(-0.9, 0.9));
        }

        // A hubcap spinning down: a ring whose wobble gets faster until it lies flat.
        int h0 = (int)(1.05 * Rate), hn = (int)(1.45 * Rate); var hub = new double[hn]; double wob = 0;
        for (int i = 0; i < hn; i++)
        {
            double t = (double)i / Rate, wf = 3 + 13 * Math.Pow(t / 1.45, 1.6);
            wob += 2 * Math.PI * wf / Rate;
            double env = Math.Pow(Math.Abs(Math.Sin(wob)), 6) * (1 - t / 1.45) * 0.09;
            hub[i] = env * (Math.Sin(2 * Math.PI * 1180 * t) + 0.6 * Math.Sin(2 * Math.PI * 2950 * t) + 0.3 * Math.Sin(2 * Math.PI * 4710 * t));
        }
        Mix(l, r, h0, hub, 0.55);

        Finish(l, r, 0.15, 0.89);
        right = r;
        return l;
    }

    // A soft mallet on wood (marimba-like): the 4th partial is what makes it wooden, not metallic.
    static double[] Mallet(double f, double seconds, double glide)
    {
        int n = (int)(seconds * Rate);
        var s = new double[n]; double p1 = 0, p4 = 0, p10 = 0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / Rate, ff = f * (1 + glide * Math.Min(1.0, t / 0.25));
            p1 += 2 * Math.PI * ff / Rate; p4 += 2 * Math.PI * ff * 3.93 / Rate; p10 += 2 * Math.PI * ff * 9.2 / Rate;
            double v = Math.Exp(-t / 0.22) * Math.Sin(p1) + 0.35 * Math.Exp(-t / 0.045) * Math.Sin(p4) + 0.08 * Math.Exp(-t / 0.012) * Math.Sin(p10);
            s[i] = v * Math.Min(1.0, i / (0.003 * Rate));
        }
        var click = NoiseBurst(0.02, 0.003, 1500, false, 0.15, 0);
        for (int i = 0; i < click.Length && i < n; i++) s[i] += click[i];
        return s;
    }

    static double[] Question(out double[] right)
    {
        int n = (int)(0.7 * Rate);
        var l = new double[n]; var r = new double[n];
        Mix(l, r, 0, Mallet(392.0, 0.5, 0), -0.1);                         // G4
        Mix(l, r, (int)(0.15 * Rate), Mallet(587.33, 0.55, 0.025), 0.1);    // D5, rising a little at the end
        Finish(l, r, 0.08, 0.7);
        right = r;
        return l;
    }

    static void Finish(double[] l, double[] r, double fadeSeconds, double peakTarget)
    {
        int n = l.Length, fade = (int)(fadeSeconds * Rate);
        for (int i = n - fade; i < n; i++) { double g = (double)(n - i) / fade; l[i] *= g; r[i] *= g; }
        double peak = 0;
        for (int i = 0; i < n; i++) peak = Math.Max(peak, Math.Max(Math.Abs(l[i]), Math.Abs(r[i])));
        double k = peakTarget / peak;
        for (int i = 0; i < n; i++) { l[i] *= k; r[i] *= k; }
    }

    static void Write(string path, double[] l, double[] r)
    {
        using (var w = new BinaryWriter(File.Create(path)))
        {
            int bytes = l.Length * 4;
            w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' }); w.Write(36 + bytes);
            w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
            w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' }); w.Write(bytes);
            for (int i = 0; i < l.Length; i++)
            {
                w.Write((short)Math.Round(Math.Max(-1, Math.Min(1, l[i])) * 32767));
                w.Write((short)Math.Round(Math.Max(-1, Math.Min(1, r[i])) * 32767));
            }
        }
    }

    static int Main(string[] args)
    {
        string folder = args.Length > 0 ? args[0] : ".";
        double[] r;
        var l = Crash(out r); Write(Path.Combine(folder, "Limit.wav"), l, r);
        l = Question(out r); Write(Path.Combine(folder, "Question.wav"), l, r);
        Console.WriteLine("Limit.wav and Question.wav written to " + Path.GetFullPath(folder));
        return 0;
    }
}
