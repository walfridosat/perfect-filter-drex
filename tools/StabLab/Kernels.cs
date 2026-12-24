using PerfectFilterAdaptive.Core;

namespace StabLab;

public static partial class Program
{
    static partial void ExtraModes(string mode, ref bool handled)
    {
        switch (mode)
        {
            case "response": Response(); handled = true; break;
            case "eval": Eval.Run(kv); handled = true; break;
            case "plot": PlotMode.Run(kv); handled = true; break;
            case "verify": Verify.Run(kv); handled = true; break;
        }
    }

    public static EstimatorOptions Options(Dictionary<string, string> d)
    {
        var o = new EstimatorOptions();
        double Gd(string k, double def) => d.TryGetValue(k, out var v) ? double.Parse(v, C) : def;
        return o with
        {
            NominalRateHz = 1000,
            LatencyMs = Gd("L", 0), StillCutoffHz = Gd("still", 20), MotionCutoffHz = Gd("motion", 60),
            Order = (int)Gd("order", 3), MotionThreshold = Gd("thr", 5), MotionRamp = Gd("ramp", 2),
            ReleaseMs = Gd("release", 40), AttackMs = Gd("attack", 1.5), WindowMs = Gd("window", 100),
            OutlierThreshold = Gd("outlier", 8), MaxLookaheadSamples = Gd("ahead", 4),
        };
    }

    // Gain and group delay of the endpoint kernels (offset 0 = "now" at the newest sample).
    static void Response()
    {
        var o = Options(kv);
        var bank = KernelBank.Build(o, 1000);
        int n = bank.MaxN;
        double[] freqs = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 14, 16, 18, 20, 25, 30, 40, 60, 100 };
        var offs = S("offs", "0").Split(',').Select(v => int.Parse(v)).ToArray();
        foreach (int level in new[] { 0, bank.Levels - 1 })
        {
            Console.WriteLine($"level {level} ({bank.CutoffHz[level]:0.0} Hz), n={n}, order {bank.Order}");
            Console.WriteLine($"{"Hz",6} " + string.Join(" ", offs.Select(of => $"{"gain@" + of,8} {"dly@" + of,8}")));
            foreach (double f in freqs)
            {
                Console.Write($"{f,6:0} ");
                foreach (int of in offs)
                {
                    var k = bank.Kernel(n, level, of);
                    (double g, double d) = GainDelay(k, f, 1000);
                    Console.Write($"{g,8:0.000} {d + of,8:0.00} ");
                }
                Console.WriteLine();
            }
        }
    }

    public static (double gain, double delayMs) GainDelay(ReadOnlySpan<double> kspan, double f, double rate)
    {
        double[] k = kspan.ToArray();
        int n = k.Length;
        double Phase(double ff, out double mag)
        {
            double re = 0, im = 0;
            for (int j = 0; j < n; j++)
            {
                double age = n - 1 - j;   // samples before now
                double w = -2 * Math.PI * ff * age / rate;
                re += k[j] * Math.Cos(w); im += k[j] * Math.Sin(w);
            }
            mag = Math.Sqrt(re * re + im * im);
            return Math.Atan2(im, re);
        }
        double p0 = Phase(f, out double m);
        double df = 0.01;
        double p1 = Phase(f + df, out _);
        double dp = p1 - p0; while (dp > Math.PI) dp -= 2 * Math.PI; while (dp < -Math.PI) dp += 2 * Math.PI;
        double delay = -dp / (2 * Math.PI * df) * 1000.0;
        return (m, delay);
    }
}
