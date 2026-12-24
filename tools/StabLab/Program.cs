using System.Globalization;
using System.Diagnostics;

namespace StabLab;

public static partial class Program
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    static Dictionary<string, string> kv;
    static double G(string k, double d) => kv.TryGetValue(k, out var v) ? double.Parse(v, C) : d;
    static string S(string k, string d) => kv.TryGetValue(k, out var v) ? v : d;

    public static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        CultureInfo.DefaultThreadCurrentCulture = C;
        Thread.CurrentThread.CurrentCulture = C;
        string mode = args.Length > 0 ? args[0] : "spectrum";
        kv = args.Skip(1).Select(a => a.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        switch (mode)
        {
            case "spectrum": Spectrum(); break;
            default: Extra(mode); break;
        }
    }

    static partial void ExtraModes(string mode, ref bool handled);
    static void Extra(string mode)
    {
        bool handled = false;
        ExtraModes(mode, ref handled);
        if (!handled) Console.WriteLine("unknown mode " + mode);
    }

    public static Log LoadArg()
    {
        string f = S("file", "");
        var sw = Stopwatch.StartNew();
        var log = Log.Load(f, (long)G("max", 4e8), G("skip", 0) * 1000, G("take", 1e12) * 1000);
        Console.Error.WriteLine($"{log.Name}: {log.T.Length:N0} reports, {log.Strokes.Count} strokes, {log.Seconds:0} s of pen ({sw.Elapsed.TotalSeconds:0.0}s)");
        return log;
    }

    // Power spectrum of the raw pen position in 512 ms windows, grouped by how fast the pen moves.
    static void Spectrum()
    {
        var log = LoadArg();
        int N = (int)G("n", 512);
        double[] edges = { 0, 0.3, 1, 3, 10, 1e9 };
        string[] names = { "<0.3", "0.3-1", "1-3", "3-10", ">10" };
        int B = names.Length;
        var psd = new double[B, N / 2 + 1]; var cnt = new long[B];
        var hann = new double[N]; double wss = 0;
        for (int i = 0; i < N; i++) { hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1)); wss += hann[i] * hann[i]; }
        var re = new double[N]; var im = new double[N];
        var ex = new double[N]; var ey = new double[N];
        foreach (var (s, e) in log.Strokes)
        {
            for (int a = s; a + N <= e; a += N / 2)
            {
                bool ok = true;
                for (int k = a + 1; k < a + N && ok; k++) { double dt = log.T[k] - log.T[k - 1]; ok = dt > 0.4 && dt < 1.6; }
                if (!ok) continue;
                // activity: mean speed of a 25-sample moving average, counts/ms
                double sp = 0; int m = 0;
                for (int k = a + 12; k + 12 < a + N; k += 4)
                {
                    double dx = log.X[k + 12] - log.X[k - 12], dy = log.Y[k + 12] - log.Y[k - 12];
                    sp += Math.Sqrt(dx * dx + dy * dy) / 24.0; m++;
                }
                sp /= m;
                int b = 0; while (b < B - 1 && sp >= edges[b + 1]) b++;
                // quadratic detrend per axis
                Detrend(log.X, a, N, ex); Detrend(log.Y, a, N, ey);
                for (int axis = 0; axis < 2; axis++)
                {
                    var src = axis == 0 ? ex : ey;
                    for (int i = 0; i < N; i++) { re[i] = src[i] * hann[i]; im[i] = 0; }
                    Fft.Transform(re, im);
                    for (int f = 0; f <= N / 2; f++) psd[b, f] += (re[f] * re[f] + im[f] * im[f]) / wss;
                }
                cnt[b]++;
            }
        }
        double df = 1000.0 / N;
        Console.WriteLine($"windows of {N} ms; frequency step {df:0.00} Hz; PSD of x+y in dB(counts^2/Hz)");
        Console.Write($"{"Hz",6}");
        for (int b = 0; b < B; b++) Console.Write($" {names[b] + " (" + cnt[b] + ")",16}");
        Console.WriteLine();
        int fmax = (int)Math.Min(N / 2, G("fmax", 60) / df);
        for (int f = 1; f <= fmax; f++)
        {
            Console.Write($"{f * df,6:0.0}");
            for (int b = 0; b < B; b++)
            {
                double v = cnt[b] > 0 ? 2 * psd[b, f] / cnt[b] / 1000.0 : double.NaN;   // one-sided, per Hz
                Console.Write($" {10 * Math.Log10(v),16:0.0}");
            }
            Console.WriteLine();
        }
        // RMS displacement per band, counts
        (double lo, double hi)[] bands = { (0.5, 3), (3, 6), (6, 9), (9, 12), (12, 15), (15, 20), (20, 30), (30, 60), (60, 500) };
        Console.WriteLine("\nRMS displacement (counts, x and y combined) per band:");
        Console.Write($"{"band Hz",10}");
        for (int b = 0; b < B; b++) Console.Write($" {names[b],10}");
        Console.WriteLine();
        foreach (var (lo, hi) in bands)
        {
            Console.Write($"{lo + "-" + hi,10}");
            for (int b = 0; b < B; b++)
            {
                double sum = 0;
                for (int f = 1; f <= N / 2; f++) { double fr = f * df; if (fr >= lo && fr < hi) sum += 2 * psd[b, f] / Math.Max(1, cnt[b]) / 1000.0 * df; }
                Console.Write($" {Math.Sqrt(sum),10:0.00}");
            }
            Console.WriteLine();
        }
    }

    static void Detrend(double[] src, int a, int n, double[] dst)
    {
        // least-squares quadratic on t in [-1, 1]
        double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, b0 = 0, b1 = 0, b2 = 0;
        for (int i = 0; i < n; i++)
        {
            double t = 2.0 * i / (n - 1) - 1, v = src[a + i];
            double t2 = t * t;
            s0 += 1; s1 += t; s2 += t2; s3 += t2 * t; s4 += t2 * t2;
            b0 += v; b1 += v * t; b2 += v * t2;
        }
        var A = new double[,] { { s0, s1, s2 }, { s1, s2, s3 }, { s2, s3, s4 } };
        var c = Solve3(A, new[] { b0, b1, b2 });
        for (int i = 0; i < n; i++) { double t = 2.0 * i / (n - 1) - 1; dst[i] = src[a + i] - (c[0] + c[1] * t + c[2] * t * t); }
    }

    public static double[] Solve3(double[,] A, double[] b)
    {
        int n = b.Length; var m = (double[,])A.Clone(); var v = (double[])b.Clone();
        for (int k = 0; k < n; k++)
        {
            int p = k; for (int i = k + 1; i < n; i++) if (Math.Abs(m[i, k]) > Math.Abs(m[p, k])) p = i;
            for (int j = 0; j < n; j++) (m[k, j], m[p, j]) = (m[p, j], m[k, j]); (v[k], v[p]) = (v[p], v[k]);
            for (int i = k + 1; i < n; i++) { double f = m[i, k] / m[k, k]; for (int j = k; j < n; j++) m[i, j] -= f * m[k, j]; v[i] -= f * v[k]; }
        }
        var z = new double[n];
        for (int i = n - 1; i >= 0; i--) { double q = v[i]; for (int j = i + 1; j < n; j++) q -= m[i, j] * z[j]; z[i] = q / m[i, i]; }
        return z;
    }
}
