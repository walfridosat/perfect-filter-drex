using System.Globalization;
using PerfectFilterAdaptive.Core;

namespace StabLab;

// Checks a real plugin CSV log:
//  1. replays it row by row exactly as AdaptivePerfectFilterV2 does (push on 'i', estimate + zone on 'o', 700 Hz first
//     bank swapped for the measured rate like WatchRate/FinishBuild) with the zone on and off, and compares with the
//     cursor the plugin really sent;
//  2. measures the real output: frozen share and cursor path while the pen holds still, lag while moving, output rate.
public static class Verify
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    static double P = 0.558;   // px per count on the user's area
    static bool DoLag = true;

    struct Row { public bool Out; public double T, X, Y; }

    static List<Row> Load(string path, double skipS, double takeS)
    {
        var rows = new List<Row>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        sr.ReadLine();
        string? line; double t0 = double.NaN;
        while ((line = sr.ReadLine()) != null)
        {
            if (line.Length < 8) continue;
            char k = line[0]; if (k != 'i' && k != 'o') continue;
            int a = line.IndexOf(',', 2); if (a < 0) continue;
            int b = line.IndexOf(',', a + 1); if (b < 0) continue;
            int c = line.IndexOf(',', b + 1); if (c < 0) continue;
            if (!double.TryParse(line.AsSpan(2, a - 2), NumberStyles.Float, C, out double t)) continue;
            if (!double.TryParse(line.AsSpan(a + 1, b - a - 1), NumberStyles.Float, C, out double x)) continue;
            if (!double.TryParse(line.AsSpan(b + 1, c - b - 1), NumberStyles.Float, C, out double y)) continue;
            if (double.IsNaN(t0)) t0 = t;
            if (t - t0 < skipS * 1000) continue;
            if (takeS > 0 && t - t0 > (skipS + takeS) * 1000) break;
            rows.Add(new Row { Out = k == 'o', T = t, X = x, Y = y });
        }
        return rows;
    }

    static (double[] x, double[] y, bool[] ok) Replay(List<Row> rows, EstimatorOptions opt, HoldZone? zone, int swapDelay)
    {
        int n = rows.Count;
        var rx = new double[n]; var ry = new double[n]; var ok = new bool[n];
        AdaptiveEstimator? est = null;
        KernelBank? pending = null; int wait = 0, mismatch = 0;
        double lastArr = double.NaN;
        zone?.Reset();
        for (int i = 0; i < n; i++)
        {
            var r = rows[i];
            if (!r.Out)
            {
                est ??= new AdaptiveEstimator(opt, KernelBank.Build(opt, opt.NominalRateHz));
                if (pending is not null && wait-- <= 0) { est.SetBank(pending); pending = null; mismatch = 0; }
                if (!double.IsNaN(lastArr) && r.T - lastArr > Math.Max(25.0, 5 * est.Clock.PeriodMs)) { est.Reset(); zone?.Reset(); }
                lastArr = r.T;
                est.Push(r.X, r.Y, r.T);
                zone?.PushRaw(r.X, r.Y);
                if (pending is null && est.Clock.Samples >= 600)
                {
                    double rate = 1000.0 / est.Clock.PeriodMs;
                    mismatch = Math.Abs(rate / est.Bank.SampleRateHz - 1.0) > 0.08 ? mismatch + 1 : 0;
                    if (mismatch > 350) { mismatch = 0; pending = KernelBank.Build(opt, rate); wait = swapDelay; }
                }
            }
            else if (est is not null)
            {
                if (est.TryEvaluate(r.T, out double x, out double y))
                {
                    if (zone is not null && zone.Enabled && est.TryEvaluate(r.T - HoldZone.SpeedSpanMs, out double qx, out double qy))
                        zone.Apply(r.T, ref x, ref y, qx, qy);
                    rx[i] = x; ry[i] = y; ok[i] = true;
                }
                else zone?.Reset();
            }
        }
        return (rx, ry, ok);
    }

    sealed class Raw
    {
        public double[] T = Array.Empty<double>(), X = Array.Empty<double>(), Y = Array.Empty<double>();
        public int Index(double t) { int k = Array.BinarySearch(T, t); if (k < 0) k = ~k - 1; return Math.Clamp(k, 0, T.Length - 1); }
        public double Speed(double t, double span = 20)
        {
            int k = Index(t), j = Index(t - span);
            double dt = T[k] - T[j];
            return dt < span * 0.5 ? double.NaN : Math.Sqrt((X[k] - X[j]) * (X[k] - X[j]) + (Y[k] - Y[j]) * (Y[k] - Y[j])) / dt;
        }
        public bool At(double t, out double x, out double y)
        {
            x = y = 0;
            if (t < T[0] || t > T[^1]) return false;
            int k = Index(t); if (k >= T.Length - 1) { x = X[k]; y = Y[k]; return true; }
            double dt = T[k + 1] - T[k]; if (dt > 25) return false;
            double f = dt > 0 ? (t - T[k]) / dt : 0;
            x = X[k] + f * (X[k + 1] - X[k]); y = Y[k] + f * (Y[k + 1] - Y[k]); return true;
        }
    }

    // Real-output metrics for one output series.
    static string Metrics(Raw raw, double[] t, double[] x, double[] y, bool[] ok, double tFrom)
    {
        long holdPairs = 0, frozen = 0; double holdPath = 0, holdTime = 0;
        int prev = -1;
        for (int i = 0; i < t.Length; i++)
        {
            if (!ok[i] || t[i] < tFrom) continue;
            if (prev >= 0 && t[i] - t[prev] < 2.0)
            {
                double v = raw.Speed(t[i]);
                if (v < 0.3)
                {
                    holdPairs++; holdTime += t[i] - t[prev];
                    double d = Math.Sqrt((x[i] - x[prev]) * (x[i] - x[prev]) + (y[i] - y[prev]) * (y[i] - y[prev]));
                    if (d == 0) frozen++;
                    holdPath += d;
                }
            }
            prev = i;
        }
        // lag against the raw pen (linearly interpolated), per speed bin: 0.3-1, 1-3, >3 counts/ms
        var taus = Enumerable.Range(0, 231).Select(k => -3 + 0.1 * k).ToArray();
        double[] lo = { 0.3, 1, 3 }, hi = { 1, 3, 1e9 };
        var err = new double[3, taus.Length]; var cnt = new long[3];
        for (int i = 0; i < t.Length; i++)
        {
            if (!DoLag || !ok[i] || t[i] < tFrom) continue;
            double v = raw.Speed(t[i]); if (!(v > 0.3)) continue;
            int b = v < 1 ? 0 : v < 3 ? 1 : 2;
            bool all = raw.At(t[i] - taus[0], out _, out _) && raw.At(t[i] - taus[^1], out _, out _);
            if (!all) continue;
            for (int k = 0; k < taus.Length; k++) { if (!raw.At(t[i] - taus[k], out double ax, out double ay)) continue; err[b, k] += (x[i] - ax) * (x[i] - ax) + (y[i] - ay) * (y[i] - ay); }
            cnt[b]++;
        }
        string lag = "";
        for (int b = 0; b < 3; b++)
        {
            int best = 0; for (int k = 1; k < taus.Length; k++) if (err[b, k] < err[b, best]) best = k;
            lag += cnt[b] > 0 ? $"{(b == 0 ? ".3-1" : b == 1 ? "1-3" : ">3")}: {taus[best]:0.0} ms  " : "";
        }
        return $"parado: {holdPairs} pares, congelado {100.0 * frozen / Math.Max(1, holdPairs):0.0}%, caminho {holdPath / Math.Max(1e-9, holdTime) * 50 * P:0.00} px/50ms | atraso em movimento: {lag}";
    }

    public static void Run(Dictionary<string, string> kv)
    {
        string file = kv["file"];
        if (kv.TryGetValue("pxc", out var pxc)) P = double.Parse(pxc, C);
        double skip = kv.TryGetValue("skip", out var s) ? double.Parse(s, C) : 0;
        double take = kv.TryGetValue("take", out var tk) ? double.Parse(tk, C) : 0;
        bool replay = !kv.TryGetValue("replay", out var rp) || rp != "0";
        DoLag = !kv.TryGetValue("lag", out var lg) || lg != "0";
        var rows = Load(file, skip, take);
        var ins = rows.Where(r => !r.Out).ToList();
        var outs = rows.Where(r => r.Out).ToList();
        var raw = new Raw { T = ins.Select(r => r.T).ToArray(), X = ins.Select(r => r.X).ToArray(), Y = ins.Select(r => r.Y).ToArray() };
        Console.WriteLine($"{Path.GetFileName(file)}: {ins.Count} reports, {outs.Count} saídas");
        if (ins.Count < 100) return;

        // stream health while the pen is in range
        double inRange = 0; for (int i = 1; i < raw.T.Length; i++) { double d = raw.T[i] - raw.T[i - 1]; if (d < 25) inRange += d; }
        long outsInRange = 0; double maxGap = 0; double lastOut = double.NaN; var gaps = new List<double>();
        foreach (var o in outs)
        {
            if (o.T < raw.T[0] || o.T > raw.T[^1]) continue;
            int k = raw.Index(o.T); if (k + 1 < raw.T.Length && raw.T[k + 1] - raw.T[k] >= 25) continue;
            outsInRange++;
            if (!double.IsNaN(lastOut)) { double g = o.T - lastOut; if (g < 25) { gaps.Add(g); maxGap = Math.Max(maxGap, g); } }
            lastOut = o.T;
        }
        gaps.Sort();
        double p999 = gaps.Count > 0 ? gaps[(int)(0.999 * (gaps.Count - 1))] : double.NaN;
        Console.WriteLine($"  caneta no alcance {inRange / 1000:0.0} s: reports {raw.T.Length / (inRange / 1000):0} /s, saídas {outsInRange / (inRange / 1000):0} /s ({(double)outsInRange / raw.T.Length:0.00} por report), maior intervalo entre saídas {maxGap:0.00} ms, p99.9 {p999:0.00} ms, >2 ms: {gaps.Count(g => g > 2)}");

        var ot = rows.Select(r => r.T).ToArray();
        var lx = rows.Select(r => r.X).ToArray(); var ly = rows.Select(r => r.Y).ToArray();
        double firstIn = raw.T[0];
        var loggedOk = new bool[rows.Count];
        for (int i = 0; i < rows.Count; i++) loggedOk[i] = rows[i].Out && rows[i].T >= firstIn;
        double tFrom = firstIn + (kv.TryGetValue("warm", out var w) ? double.Parse(w, C) : 2000);
        Console.WriteLine("  REAL (o que o OTD mandou):  " + Metrics(raw, ot, lx, ly, loggedOk, tFrom));
        var rawOk = rows.Select(r => !r.Out).ToArray();
        Console.WriteLine("  caneta crua (reports):      " + Metrics(raw, ot, lx, ly, rawOk, tFrom));
        if (!replay) return;

        double cpm = kv.TryGetValue("cpm", out var cp) ? double.Parse(cp, C) : 100;
        var opt = Program.Options(kv) with { NominalRateHz = kv.TryGetValue("rate0", out var r0) ? double.Parse(r0, C) : 1000 };
        HoldZone MakeZone() => new()
        {
            CountsPerMm = cpm,
            HoldRadius = double.Parse(kv.GetValueOrDefault("hold", "47"), C) * cpm / 1000,
            SideRadius = double.Parse(kv.GetValueOrDefault("side", "30"), C) * cpm / 1000,
            FadeSpeed = double.Parse(kv.GetValueOrDefault("fade", "6.8"), C) * cpm / 1000,
        };
        (double rms, double max, long n) Diff((double[] x, double[] y, bool[] ok) rp2)
        {
            double s2 = 0, mx = 0; long n = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!rows[i].Out || !rp2.ok[i] || rows[i].T < tFrom) continue;
                double d = Math.Sqrt((rp2.x[i] - lx[i]) * (rp2.x[i] - lx[i]) + (rp2.y[i] - ly[i]) * (rp2.y[i] - ly[i]));
                s2 += d * d; mx = Math.Max(mx, d); n++;
            }
            return (Math.Sqrt(s2 / Math.Max(1, n)), mx, n);
        }
        int bestDelay = 0; double bestRms = double.MaxValue;
        foreach (int dly in new[] { 0, 1, 2, 3, 5, 8, 12, 20, 30, 50, 80, 120 })
        {
            var d = Diff(Replay(rows, opt, MakeZone(), dly));
            if (d.rms < bestRms) { bestRms = d.rms; bestDelay = dly; }
        }
        var on = Replay(rows, opt, MakeZone(), bestDelay);
        var off = Replay(rows, opt, null, bestDelay);
        var dOn = Diff(on); var dOff = Diff(off);
        Console.WriteLine($"  replay com zona  ({kv.GetValueOrDefault("hold", "40")}/{kv.GetValueOrDefault("side", "30")} µm, {cpm} cont/mm, troca de banco +{bestDelay} reports): diferença p/ o real RMS {dOn.rms * P:0.000} px, máx {dOn.max * P:0.000} px ({dOn.n} saídas)");
        Console.WriteLine($"  replay SEM zona: diferença p/ o real RMS {dOff.rms * P:0.000} px, máx {dOff.max * P:0.000} px");
        Console.WriteLine("  replay SEM zona, métricas:  " + Metrics(raw, ot, off.x, off.y, off.ok, tFrom));
        Console.WriteLine("  replay COM zona, métricas:  " + Metrics(raw, ot, on.x, on.y, on.ok, tFrom));
    }
}

