using System.Globalization;
using PerfectFilterAdaptive.Core;

namespace StabLab;

public interface IStab
{
    string Name { get; }
    void Reset();
    void Push(double x, double y, double t);
    bool Eval(double now, out double x, out double y);
}

public sealed class RawHold : IStab
{
    double x, y; bool have;
    public string Name => "raw";
    public void Reset() { have = false; }
    public void Push(double px, double py, double t) { x = px; y = py; have = true; }
    public bool Eval(double now, out double ox, out double oy) { ox = x; oy = y; return have; }
}

public sealed class Drex : IStab
{
    readonly AdaptiveEstimator est;
    public string Name { get; }
    public Drex(EstimatorOptions o, string name) { est = new AdaptiveEstimator(o, KernelBank.Build(o, 1000)); Name = name; }
    public AdaptiveEstimator Est => est;
    public void Reset() => est.Reset();
    public void Push(double x, double y, double t) => est.Push(x, y, t);
    public bool Eval(double now, out double x, out double y) => est.TryEvaluate(now, out x, out y);
}

public sealed class Stroke
{
    public double[] T, X, Y, RX, RY, V, LX, LY;   // arrival, raw, reference, reference speed (counts/ms), low reference
    int hint;
    public bool RefAt(double t, out double x, out double y)
    {
        x = y = 0;
        int n = T.Length;
        if (t < T[0] || t > T[n - 1]) return false;
        int k = Math.Clamp(hint, 0, n - 2);
        while (k > 0 && T[k] > t) k--;
        while (k < n - 2 && T[k + 1] <= t) k++;
        hint = k;
        double dt = T[k + 1] - T[k];
        double f = dt > 0 ? Math.Clamp((t - T[k]) / dt, 0, 1) : 0;
        x = RX[k] + (RX[k + 1] - RX[k]) * f; y = RY[k] + (RY[k + 1] - RY[k]) * f;
        return true;
    }
    int hint2;
    public bool LowAt(double t, out double x, out double y)
    {
        x = y = 0;
        int n = T.Length;
        if (t < T[0] || t > T[n - 1]) return false;
        int k = Math.Clamp(hint2, 0, n - 2);
        while (k > 0 && T[k] > t) k--;
        while (k < n - 2 && T[k + 1] <= t) k++;
        hint2 = k;
        double dt = T[k + 1] - T[k];
        double f = dt > 0 ? Math.Clamp((t - T[k]) / dt, 0, 1) : 0;
        x = LX[k] + (LX[k + 1] - LX[k]) * f; y = LY[k] + (LY[k + 1] - LY[k]) * f;
        return true;
    }
    public int IndexAt(double t)
    {
        int k = Array.BinarySearch(T, t); if (k < 0) k = ~k - 1;
        return Math.Clamp(k, 0, T.Length - 1);
    }
}

public static class Eval
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    public const double Step = 0.5;      // output grid, ms (2 kHz timer)
    public const double WarmMs = 100;
    public static double LowHz = 5;

    public static List<Stroke> Prepare(Log log, double refHz = 40)
    {
        var list = new List<Stroke>();
        foreach (var (s, e) in log.Strokes)
        {
            int n = e - s;
            if (n < 400) continue;
            var st = new Stroke { T = log.T[s..e], X = log.X[s..e], Y = log.Y[s..e] };
            st.RX = WH(st.X, refHz, 1000); st.RY = WH(st.Y, refHz, 1000); st.LX = WH(st.X, LowHz, 1000); st.LY = WH(st.Y, LowHz, 1000);
            st.V = new double[n];
            for (int k = 0; k < n; k++)
            {
                int a = Math.Max(0, k - 6), b = Math.Min(n - 1, k + 6);
                double dt = st.T[b] - st.T[a];
                st.V[k] = dt > 0 ? Math.Sqrt(Sq(st.RX[b] - st.RX[a]) + Sq(st.RY[b] - st.RY[a])) / dt : 0;
            }
            list.Add(st);
        }
        return list;
    }

    static double Sq(double v) => v * v;

    // Zero-phase Whittaker-Henderson order 3 over a whole stroke (banded Cholesky).
    public static double[] WH(double[] src, double cutoffHz, double rateHz)
    {
        int n = src.Length;
        double w = 2 * Math.Sin(Math.PI * cutoffHz / rateHz);
        double mu = 1 / Math.Pow(w, 6);
        const int bw = 3;
        var band = new double[n, bw + 1];
        double[] st = { -1, 3, -3, 1 };
        for (int r = 0; r + 3 < n; r++)
            for (int p = 0; p < 4; p++)
                for (int q = 0; q <= p; q++)
                    band[r + p, p - q] += mu * st[p] * st[q];
        for (int i = 0; i < n; i++) band[i, 0] += 1;
        for (int i = 0; i < n; i++)
            for (int d = bw; d >= 0; d--)
            {
                int j = i - d; if (j < 0) continue;
                double v = band[i, d];
                for (int k = Math.Max(0, i - bw); k < j; k++) v -= band[i, i - k] * band[j, j - k];
                band[i, d] = d == 0 ? Math.Sqrt(v) : v / band[j, 0];
            }
        var z = new double[n];
        for (int i = 0; i < n; i++)
        {
            double v = src[i];
            for (int k = Math.Max(0, i - bw); k < i; k++) v -= band[i, i - k] * z[k];
            z[i] = v / band[i, 0];
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double v = z[i];
            for (int k = i + 1; k <= Math.Min(n - 1, i + bw); k++) v -= band[k, k - i] * z[k];
            z[i] = v / band[i, 0];
        }
        return z;
    }

    public sealed class Out { public double[] T, X, Y; public int Warm; }

    public static Out Simulate(IStab f, Stroke s)
    {
        f.Reset();
        int n = s.T.Length;
        int m = (int)((s.T[n - 1] - s.T[0]) / Step) + 1;
        var o = new Out { T = new double[m], X = new double[m], Y = new double[m] };
        int k = 0, c = 0;
        for (int i = 0; i < m; i++)
        {
            double t = s.T[0] + i * Step;
            while (k < n && s.T[k] <= t) { f.Push(s.X[k], s.Y[k], s.T[k]); k++; }
            if (!f.Eval(t, out double x, out double y)) { x = s.X[Math.Max(0, k - 1)]; y = s.Y[Math.Max(0, k - 1)]; }
            o.T[c] = t; o.X[c] = x; o.Y[c] = y; c++;
        }
        o.Warm = (int)(WarmMs / Step);
        return o;
    }

    public static readonly double[] SpeedEdges = { 0, 0.3, 1, 3, 10, 1e9 };
    public static readonly string[] SpeedNames = { "<0.3", "0.3-1", "1-3", "3-10", ">10" };
    public static readonly (double lo, double hi)[] Bands = { (3, 6), (6, 9), (9, 12), (12, 15), (15, 20), (20, 30), (30, 60), (60, 500) };
    static int Bin(double v) { int b = 0; while (b < SpeedEdges.Length - 2 && v >= SpeedEdges[b + 1]) b++; return b; }

    public sealed class Result
    {
        public string Name;
        public double[] LagMs = new double[5], RmsNow = new double[5], RmsAtLag = new double[5];
        public long[] N = new long[5];
        public double[,] Band = new double[5, Bands.Length]; public long[] Windows = new long[5];
        public double OverMean, OverP90, BehindMean, OnsetMean, OnsetP50, OnsetP90; public int Stops, Starts;
        public double[] OnFast = new double[6], OnSlow = new double[6]; public int NFast, NSlow;   // p50 x3 then p90 x3
        public double Jerk; // RMS of 3rd difference of output at 1 kHz, counts
        public double[] Iso = new double[5], Lat = new double[5], Lon = new double[5];
        public double HoldPath, HoldRms, LandExtra, LandOut, LatAcc, ErrAll; public int HoldWin, Lands;
    }

    public static Result Score(string name, List<Stroke> strokes, List<Out> outs)
    {
        var r = new Result { Name = name };
        // ---- lag search per speed bin
        double[] taus = Enumerable.Range(0, 281).Select(i => -3 + 0.1 * i).ToArray();
        var err = new double[5, taus.Length];
        var cnt = new long[5];
        var e0 = new double[5];
        for (int si = 0; si < strokes.Count; si++)
        {
            var s = strokes[si]; var o = outs[si];
            var bins = new int[o.T.Length];
            for (int i = o.Warm; i < o.T.Length; i++) bins[i] = Bin(s.V[s.IndexAt(o.T[i])]);
            for (int ti = 0; ti < taus.Length; ti++)
            {
                double tau = taus[ti];
                for (int i = o.Warm; i < o.T.Length; i++)
                {
                    if (!s.RefAt(o.T[i] - tau, out double rx, out double ry)) continue;
                    double e = Sq(o.X[i] - rx) + Sq(o.Y[i] - ry);
                    err[bins[i], ti] += e;
                    if (ti == 30) { cnt[bins[i]]++; e0[bins[i]] += e; }
                }
            }
        }
        for (int b = 0; b < 5; b++)
        {
            int best = 30;
            for (int ti = 0; ti < taus.Length; ti++) if (err[b, ti] < err[b, best]) best = ti;
            r.LagMs[b] = taus[best];
            r.N[b] = cnt[b];
            r.RmsNow[b] = cnt[b] > 0 ? Math.Sqrt(e0[b] / cnt[b]) : double.NaN;
            r.RmsAtLag[b] = cnt[b] > 0 ? Math.Sqrt(err[b, best] / cnt[b]) : double.NaN;
        }

        // ---- "robotic" metrics on the 1 kHz output series
        {
            double hp = 0, hr = 0; int hw = 0; double le = 0, lo2 = 0; int ln = 0; double la = 0; long lan = 0;
            double ea = 0; long ean = 0;
            for (int si = 0; si < strokes.Count; si++)
            {
                var s = strokes[si]; var o = outs[si];
                int m = (o.T.Length - o.Warm) / 2;
                if (m < 200) continue;
                var ox = new double[m]; var oy = new double[m]; var ot = new double[m]; var ov = new double[m];
                for (int j = 0; j < m; j++) { int i = o.Warm + 2 * j; ox[j] = o.X[i]; oy[j] = o.Y[i]; ot[j] = o.T[i]; ov[j] = s.V[s.IndexAt(ot[j])]; }
                // holds: 50 ms windows with the reference below 0.3 counts/ms throughout
                for (int a = 0; a + 50 <= m;)
                {
                    bool hold = true; for (int j = a; j < a + 50 && hold; j++) hold = ov[j] < 0.3;
                    if (!hold) { a += 5; continue; }
                    double path = 0, mx = 0, my = 0;
                    for (int j = a + 1; j < a + 50; j++) path += Math.Sqrt(Sq(ox[j] - ox[j - 1]) + Sq(oy[j] - oy[j - 1]));
                    for (int j = a; j < a + 50; j++) { mx += ox[j]; my += oy[j]; }
                    mx /= 50; my /= 50; double v2 = 0;
                    for (int j = a; j < a + 50; j++) v2 += Sq(ox[j] - mx) + Sq(oy[j] - my);
                    hp += path; hr += Math.Sqrt(v2 / 50); hw++;
                    a += 50;
                }
                // sideways acceleration while moving (1-10 counts/ms): path fuzz
                for (int j = 3; j < m - 3; j++)
                {
                    if (ov[j] < 1 || ov[j] >= 10) continue;
                    if (!s.RefAt(ot[j] + 3, out double fbx, out double fby) || !s.RefAt(ot[j] - 3, out double fax, out double fay)) continue;
                    double ux = fbx - fax, uy = fby - fay, ul = Math.Sqrt(ux * ux + uy * uy); if (ul < 1e-6) continue;
                    ux /= ul; uy /= ul;
                    double acx = ox[j + 1] - 2 * ox[j] + ox[j - 1], acy = oy[j + 1] - 2 * oy[j] + oy[j - 1];
                    double lat = -acx * uy + acy * ux;
                    la += lat * lat; lan++;
                }
                // spatial error at lag 0, all samples
                for (int j = 0; j < m; j++) { if (s.RefAt(ot[j], out double rx, out double ry)) { ea += Sq(ox[j] - rx) + Sq(oy[j] - ry); ean++; } }
                // landings: path length minus net displacement in the 150 ms after a stop
                int n = s.T.Length;
                for (int k = 140; k < n - 200; k++)
                {
                    if (!(s.V[k] < 0.5)) continue;
                    double vmax = 0; for (int q = k - 30; q <= k - 5; q++) vmax = Math.Max(vmax, s.V[q]);
                    if (vmax < 4) continue;
                    bool quiet = true; for (int q = k; q <= k + 30 && quiet; q++) quiet = s.V[q] < 1.0;
                    if (!quiet) continue;
                    int j0 = (int)((s.T[k] - ot[0])), j1 = j0 + 150;
                    if (j0 < 1 || j1 >= m) { k += 40; continue; }
                    double path = 0;
                    for (int j = j0 + 1; j <= j1; j++) path += Math.Sqrt(Sq(ox[j] - ox[j - 1]) + Sq(oy[j] - oy[j - 1]));
                    double net = Math.Sqrt(Sq(ox[j1] - ox[j0]) + Sq(oy[j1] - oy[j0]));
                    le += path - net; lo2 += path; ln++;
                    k += 40;
                }
            }
            r.HoldPath = hw > 0 ? hp / hw : double.NaN; r.HoldRms = hw > 0 ? hr / hw : double.NaN; r.HoldWin = hw;
            r.LandExtra = ln > 0 ? le / ln : double.NaN; r.LandOut = ln > 0 ? lo2 / ln : double.NaN; r.Lands = ln;
            r.LatAcc = lan > 0 ? Math.Sqrt(la / lan) : double.NaN;
            r.ErrAll = ean > 0 ? Math.Sqrt(ea / ean) : double.NaN;
        }

        // ---- wobble around the low (robotic) reference path: isotropic, sideways and along the path
        {
            var si2 = new double[5]; var sl2 = new double[5]; var sn2 = new double[5]; var cn = new long[5];
            for (int si = 0; si < strokes.Count; si++)
            {
                var s = strokes[si]; var o = outs[si];
                for (int i = o.Warm; i < o.T.Length; i++)
                {
                    double t = o.T[i];
                    if (!s.LowAt(t - 5, out double ax, out double ay) || !s.LowAt(t + 5, out double bx2, out double by2) || !s.LowAt(t, out double lx, out double ly)) continue;
                    int b = Bin(s.V[s.IndexAt(t)]);
                    double ex = o.X[i] - lx, ey = o.Y[i] - ly;
                    si2[b] += ex * ex + ey * ey; cn[b]++;
                    double ux = bx2 - ax, uy = by2 - ay, ul = Math.Sqrt(ux * ux + uy * uy);
                    if (ul > 0.5) { ux /= ul; uy /= ul; double lon = ex * ux + ey * uy, lat = -ex * uy + ey * ux; sl2[b] += lat * lat; sn2[b] += lon * lon; }
                }
            }
            for (int b = 0; b < 5; b++) { r.Iso[b] = Math.Sqrt(si2[b] / Math.Max(1, cn[b])); r.Lat[b] = Math.Sqrt(sl2[b] / Math.Max(1, cn[b])); r.Lon[b] = Math.Sqrt(sn2[b] / Math.Max(1, cn[b])); }
        }

        // ---- spectrum of the output at 1 kHz in 512-sample windows, binned by mean reference speed
        const int W = 512;
        var hann = new double[W]; double wss = 0;
        for (int i = 0; i < W; i++) { hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (W - 1)); wss += hann[i] * hann[i]; }
        var re = new double[W]; var im = new double[W]; var bx = new double[W]; var by = new double[W]; var tmp = new double[W];
        double jerk = 0; long jn = 0;
        for (int si = 0; si < strokes.Count; si++)
        {
            var s = strokes[si]; var o = outs[si];
            // 1 kHz series: every other grid sample
            int m = (o.T.Length - o.Warm) / 2;
            if (m < 8) continue;
            var sx = new double[m]; var sy = new double[m]; var sv = new double[m];
            for (int j = 0; j < m; j++) { int i = o.Warm + 2 * j; sx[j] = o.X[i]; sy[j] = o.Y[i]; sv[j] = s.V[s.IndexAt(o.T[i])]; }
            for (int j = 3; j < m; j++) { jerk += Sq(sx[j] - 3 * sx[j - 1] + 3 * sx[j - 2] - sx[j - 3]) + Sq(sy[j] - 3 * sy[j - 1] + 3 * sy[j - 2] - sy[j - 3]); jn++; }
            for (int a = 0; a + W <= m; a += W / 2)
            {
                double sp = 0; for (int j = a; j < a + W; j++) sp += sv[j]; sp /= W;
                int b = Bin(sp);
                for (int axis = 0; axis < 2; axis++)
                {
                    var src = axis == 0 ? sx : sy;
                    Detrend(src, a, W, tmp);
                    for (int j = 0; j < W; j++) { re[j] = tmp[j] * hann[j]; im[j] = 0; }
                    Fft.Transform(re, im);
                    for (int f = 1; f <= W / 2; f++)
                    {
                        double fr = f * 1000.0 / W, p = 2 * (re[f] * re[f] + im[f] * im[f]) / wss / 1000.0 * (1000.0 / W);
                        for (int bi = 0; bi < Bands.Length; bi++) if (fr >= Bands[bi].lo && fr < Bands[bi].hi) r.Band[b, bi] += p;
                    }
                }
                r.Windows[b]++;
            }
        }
        for (int b = 0; b < 5; b++) for (int bi = 0; bi < Bands.Length; bi++) r.Band[b, bi] = r.Windows[b] > 0 ? Math.Sqrt(r.Band[b, bi] / r.Windows[b]) : double.NaN;
        r.Jerk = Math.Sqrt(jerk / Math.Max(1, jn));

        // ---- stops: overshoot past the reference along the approach direction, and how far behind at the stop
        var overs = new List<double>(); var behind = new List<double>();
        var onsets = new List<double>();
        for (int si = 0; si < strokes.Count; si++)
        {
            var s = strokes[si]; var o = outs[si];
            int n = s.T.Length;
            for (int k = 140; k < n - 70; k++)
            {
                if (!(s.V[k] < 0.5)) continue;
                double vmax = 0; for (int j = k - 30; j <= k - 5; j++) vmax = Math.Max(vmax, s.V[j]);
                if (vmax < 4) continue;
                bool quiet = true; for (int j = k; j <= k + 30 && quiet; j++) quiet = s.V[j] < 1.0;
                if (!quiet) continue;
                double dx = s.RX[k] - s.RX[k - 25], dy = s.RY[k] - s.RY[k - 25], len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 20) continue;
                dx /= len; dy /= len;
                double worst = 0, atStop = double.NaN;
                int i0 = (int)((s.T[k] - 10 - o.T[0]) / Step), i1 = (int)((s.T[k] + 60 - o.T[0]) / Step);
                for (int i = Math.Max(o.Warm, i0); i <= Math.Min(o.T.Length - 1, i1); i++)
                {
                    if (!s.RefAt(o.T[i], out double rx, out double ry)) continue;
                    double p = (o.X[i] - rx) * dx + (o.Y[i] - ry) * dy;
                    worst = Math.Max(worst, p);
                    if (double.IsNaN(atStop) && o.T[i] >= s.T[k]) atStop = -p;
                }
                overs.Add(worst); if (!double.IsNaN(atStop)) behind.Add(atStop);
                k += 40;
            }
            // starts: speed crosses 3 counts/ms after >= 40 samples below 0.7
            for (int k = 160; k < n - 80; k++)
            {
                if (!(s.V[k] >= 3 && s.V[k - 1] < 3)) continue;
                bool calm = true; for (int j = k - 60; j <= k - 20 && calm; j++) calm = s.V[j] < 0.7;
                if (!calm) continue;
                int k0 = k - 20;
                double px = s.RX[k0], py = s.RY[k0];
                double dx = s.RX[k + 20] - px, dy = s.RY[k + 20] - py, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 40) continue;
                dx /= len; dy /= len;
                const double D = 15;
                double tRef = double.NaN, tOut = double.NaN;
                for (double t = s.T[k0]; t <= s.T[k + 40]; t += 0.05)
                {
                    if (!s.RefAt(t, out double rx, out double ry)) break;
                    if ((rx - px) * dx + (ry - py) * dy >= D) { tRef = t; break; }
                }
                int i0 = (int)((s.T[k0] - o.T[0]) / Step);
                for (int i = Math.Max(o.Warm, i0); i < o.T.Length && o.T[i] <= s.T[k + 60]; i++)
                {
                    if ((o.X[i] - px) * dx + (o.Y[i] - py) * dy >= D)
                    {
                        // interpolate inside the grid step
                        double p1 = (o.X[i] - px) * dx + (o.Y[i] - py) * dy;
                        double p0 = i > 0 ? (o.X[i - 1] - px) * dx + (o.Y[i - 1] - py) * dy : p1;
                        double f = p1 > p0 ? (D - p0) / (p1 - p0) : 1;
                        tOut = o.T[i] - Step + Math.Clamp(f, 0, 1) * Step;
                        break;
                    }
                }
                if (!double.IsNaN(tRef) && !double.IsNaN(tOut) && o.T[Math.Max(o.Warm, i0)] <= s.T[k0]) onsets.Add(tOut - tRef);
                k += 60;
            }
        }
        // ---- onset at several distances: fast starts (speed crosses 3 after calm) and slow starts (crosses 0.5 after calm)
        for (int pass = 0; pass < 2; pass++)
        {
            double vth = pass == 0 ? 3 : 0.5, calmV = pass == 0 ? 0.7 : 0.2, minLen = pass == 0 ? 40 : 8;
            double[] D = pass == 0 ? OnFastD : OnSlowD;
            var L = D.Select(_ => new List<double>()).ToArray();
            for (int si = 0; si < strokes.Count; si++)
            {
                var s = strokes[si]; var o = outs[si];
                int n = s.T.Length;
                for (int k = 160; k < n - 130; k++)
                {
                    if (!(s.V[k] >= vth && s.V[k - 1] < vth)) continue;
                    bool calm = true; for (int j = k - 60; j <= k - 20 && calm; j++) calm = s.V[j] < calmV;
                    if (!calm) continue;
                    int k0 = k - 20;
                    double px = s.RX[k0], py = s.RY[k0];
                    int ke = pass == 0 ? k + 20 : k + 60;
                    double dx = s.RX[ke] - px, dy = s.RY[ke] - py, len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < minLen) continue;
                    dx /= len; dy /= len;
                    int i0 = (int)((s.T[k0] - o.T[0]) / Step);
                    if (i0 < o.Warm) continue;
                    for (int di = 0; di < D.Length; di++)
                    {
                        double tRef = double.NaN, tOut = double.NaN;
                        for (double t = s.T[k0]; t <= s.T[k + 100]; t += 0.05)
                        {
                            if (!s.RefAt(t, out double rx, out double ry)) break;
                            if ((rx - px) * dx + (ry - py) * dy >= D[di]) { tRef = t; break; }
                        }
                        for (int i = i0 + 1; i < o.T.Length && o.T[i] <= s.T[k + 120]; i++)
                        {
                            double p1 = (o.X[i] - px) * dx + (o.Y[i] - py) * dy;
                            if (p1 >= D[di])
                            {
                                double p0 = (o.X[i - 1] - px) * dx + (o.Y[i - 1] - py) * dy;
                                double f = p1 > p0 ? (D[di] - p0) / (p1 - p0) : 1;
                                tOut = o.T[i] - Step + Math.Clamp(f, 0, 1) * Step;
                                break;
                            }
                        }
                        if (!double.IsNaN(tRef) && !double.IsNaN(tOut)) L[di].Add(tOut - tRef);
                    }
                    k += 60;
                }
            }
            for (int di = 0; di < D.Length; di++)
            {
                L[di].Sort();
                var dst = pass == 0 ? r.OnFast : r.OnSlow;
                dst[di] = L[di].Count > 0 ? L[di][L[di].Count / 2] : double.NaN;
                dst[di + D.Length] = L[di].Count > 0 ? L[di][(int)(0.9 * (L[di].Count - 1))] : double.NaN;
                if (pass == 0) r.NFast = L[di].Count; else r.NSlow = L[di].Count;
            }
        }

        overs.Sort(); behind.Sort(); onsets.Sort();
        r.Stops = overs.Count; r.Starts = onsets.Count;
        r.OverMean = overs.Count > 0 ? overs.Average() : double.NaN;
        r.OverP90 = overs.Count > 0 ? overs[(int)(0.9 * (overs.Count - 1))] : double.NaN;
        r.BehindMean = behind.Count > 0 ? behind.Average() : double.NaN;
        r.OnsetMean = onsets.Count > 0 ? onsets.Average() : double.NaN;
        r.OnsetP50 = onsets.Count > 0 ? onsets[onsets.Count / 2] : double.NaN;
        r.OnsetP90 = onsets.Count > 0 ? onsets[(int)(0.9 * (onsets.Count - 1))] : double.NaN;
        return r;
    }

    // One line per config: lag, start delay, overshoot, and the kept share of three shake bands and of sensor noise
    // (slow 0.3-1 and medium 1-3 counts/ms), plus holds (<0.3).
    // 6-30 Hz wobble of the output in one speed bin, counts RMS (bands 6-9 .. 20-30)
    static double Wob(Result r, int b) { double s2 = 0; for (int i = 1; i <= 5; i++) s2 += r.Band[b, i] * r.Band[b, i]; return Math.Sqrt(s2); }

    static double BandPx(Result r, int b, int i0, int i1) { double s2 = 0; for (int i = i0; i <= i1; i++) s2 += r.Band[b, i] * r.Band[b, i]; return Math.Sqrt(s2); }

    public static readonly double[] OnFastD = { 3, 6, 15 }, OnSlowD = { 2, 4, 8 };

    public static double PxPerCount = 0.558;
    static void PrintOnset(List<Result> rs)
    {
        double P = PxPerCount;
        Console.WriteLine($"\nRESPONSE (ms after the pen; p50 / p90). fast starts ({rs[0].NFast}): time to move 3/6/15 counts ({3*P:0.0}/{6*P:0.0}/{15*P:0.0} px); slow starts ({rs[0].NSlow}): 2/4/8 counts ({2*P:0.0}/{4*P:0.0}/{8*P:0.0} px); lag = best time shift per speed bin");
        Console.WriteLine($"{"config",-36} {"fast 3",11} {"fast 6",11} {"fast 15",11} | {"slow 2",11} {"slow 4",11} {"slow 8",11} | {"lag<.3",6} {"lag.3-1",7} {"lag1-3",6} {"lag3-10",7}");
        string F(double[] a, int i) => $"{a[i],5:0.00}/{a[i + 3],5:0.0}";
        foreach (var r in rs)
            Console.WriteLine($"{r.Name,-36} {F(r.OnFast, 0),11} {F(r.OnFast, 1),11} {F(r.OnFast, 2),11} | {F(r.OnSlow, 0),11} {F(r.OnSlow, 1),11} {F(r.OnSlow, 2),11} | {r.LagMs[0],6:0.0} {r.LagMs[1],7:0.0} {r.LagMs[2],6:0.0} {r.LagMs[3],7:0.0}");
    }

    static void PrintCompact(List<Result> rs)
    {
        var raw = rs[0];
        double P = PxPerCount;
        Console.WriteLine($"ROBOTIC METRICS (px; 1 count = {P:0.000} px). hold = cursor path per 50 ms while the pen is still ({raw.HoldWin} windows); land = back-and-forth in the 150 ms after a stop ({raw.Lands} stops); fuzz = sideways acceleration while moving");
        Console.WriteLine($"{"config",-36} {"hold px/50ms",12} {"hold rms",8} {"land extra",10} {"fuzz",6} | {"start p50",9} {"p90",5} {"lag1-3",6} {"lag3-10",7} | {"err all",7} {"behind",6} {"over",5} | {"6-30 slow",9} {"6-12 med",8} {"12-30 med",9} {"30+ med",7} | {"lat 1-3",7} {"lat 3-10",8} {"lon 1-3",7}");
        foreach (var r in rs)
            Console.WriteLine($"{r.Name,-36} {r.HoldPath * P,12:0.00} {r.HoldRms * P,8:0.00} {r.LandExtra * P,10:0.0} {r.LatAcc * P,6:0.00} | {r.OnsetP50,9:0.00} {r.OnsetP90,5:0.00} {r.LagMs[2],6:0.0} {r.LagMs[3],7:0.0} | {r.ErrAll * P,7:0.00} {r.BehindMean * P,6:0.0} {r.OverMean * P,5:0.0} | {Wob(r, 1) * P,9:0.00} {BandPx(r, 2, 1, 2) * P,8:0.00} {BandPx(r, 2, 3, 5) * P,9:0.00} {BandPx(r, 2, 6, 7) * P,7:0.00} | {r.Lat[2] * P,7:0.00} {r.Lat[3] * P,8:0.00} {r.Lon[2] * P,7:0.00}");
    }
    static void Detrend(double[] src, int a, int n, double[] dst)
    {
        double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, b0 = 0, b1 = 0, b2 = 0;
        for (int i = 0; i < n; i++)
        {
            double t = 2.0 * i / (n - 1) - 1, v = src[a + i], t2 = t * t;
            s0 += 1; s1 += t; s2 += t2; s3 += t2 * t; s4 += t2 * t2; b0 += v; b1 += v * t; b2 += v * t2;
        }
        var c = Program.Solve3(new double[,] { { s0, s1, s2 }, { s1, s2, s3 }, { s2, s3, s4 } }, new[] { b0, b1, b2 });
        for (int i = 0; i < n; i++) { double t = 2.0 * i / (n - 1) - 1; dst[i] = src[a + i] - (c[0] + c[1] * t + c[2] * t * t); }
    }

    // ------------------------------------------------------------------ driver
    public static void Run(Dictionary<string, string> kv)
    {
        Compact = kv.TryGetValue("compact", out var cp) && cp == "1";
        if (kv.TryGetValue("pxc", out var pxc)) PxPerCount = double.Parse(pxc, C);
        var log = Program.LoadArg();
        var strokes = Prepare(log, kv.TryGetValue("refhz", out var rh) ? double.Parse(rh, C) : 40);
        Console.Error.WriteLine($"{strokes.Count} strokes prepared");
        var cfgs = new List<(string name, Func<IStab> make)> { ("raw", () => new RawHold()) };
        string spec = kv.TryGetValue("cfg", out var cs) ? cs : "base|";
        if (spec.StartsWith("@")) spec = string.Join(";", File.ReadAllLines(spec[1..]).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")));
        foreach (var item in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('|', 2);
            string name = parts[0].Trim();
            var d = (parts.Length > 1 ? parts[1] : "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(a => a.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
            cfgs.Add((name, () => Stabilizers.Make(d, name)));
        }
        var results = new List<Result>();
        foreach (var (name, make) in cfgs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var outs = new List<Out>();
            var f = make();
            foreach (var s in strokes) outs.Add(Simulate(f, s));
            var r = Score(name, strokes, outs);
            results.Add(r);
            Console.Error.WriteLine($"  {name}: {sw.Elapsed.TotalSeconds:0.0}s");
        }
        Print(results);
    }

    public static bool Compact;
    static void Print(List<Result> rs)
    {
        if (Compact) { PrintCompact(rs); PrintOnset(rs); return; }
        var raw = rs[0];
        Console.WriteLine("LATENCY  (lag = best time shift vs. 40 Hz zero-phase reference, ms; err = RMS counts at lag 0)");
        Console.WriteLine($"{"config",-28} {"lag 0.3-1",9} {"lag 1-3",8} {"lag 3-10",8} {"lag >10",8} | {"err 1-3",7} {"err 3-10",8} {"err >10",7} | {"start p50",9} {"start p90",9} | {"behind",6} {"over",6} {"over90",6} | {"jerk",6}");
        foreach (var r in rs)
            Console.WriteLine($"{r.Name,-28} {r.LagMs[1],9:0.0} {r.LagMs[2],8:0.0} {r.LagMs[3],8:0.0} {r.LagMs[4],8:0.0} | {r.RmsNow[2],7:0.0} {r.RmsNow[3],8:0.0} {r.RmsNow[4],7:0.0} | {r.OnsetP50,9:0.00} {r.OnsetP90,9:0.00} | {r.BehindMean,6:0.0} {r.OverMean,6:0.0} {r.OverP90,6:0.0} | {r.Jerk,6:0.00}");
        Console.WriteLine($"(stops {raw.Stops}, starts {raw.Starts}; samples per bin: {string.Join(" ", raw.N)})");
        Console.WriteLine($"\nWOBBLE around a {LowHz} Hz zero-phase path (RMS counts; 1 count = 0.56 px): iso = distance, lat = sideways, lon = along the path");
        Console.WriteLine($"{"config",-28} {"iso <0.3",8} {"iso .3-1",8} | {"lat .3-1",8} {"lat 1-3",8} {"lat 3-10",8} {"lat >10",8} | {"lon 1-3",8} {"lon 3-10",8} {"lon >10",8}");
        foreach (var r in rs)
            Console.WriteLine($"{r.Name,-28} {r.Iso[0],8:0.00} {r.Iso[1],8:0.00} | {r.Lat[1],8:0.00} {r.Lat[2],8:0.00} {r.Lat[3],8:0.00} {r.Lat[4],8:0.00} | {r.Lon[2],8:0.00} {r.Lon[3],8:0.00} {r.Lon[4],8:0.00}");
        Console.WriteLine("\nSHAKE KEPT  (RMS of the output in each band / RMS of raw, %; per speed bin, counts/ms)");
        foreach (int b in new[] { 0, 1, 2, 3 })
        {
            Console.WriteLine($"-- speed {SpeedNames[b]} ({raw.Windows[b]} windows); raw RMS counts: " + string.Join("  ", Bands.Select((bd, i) => $"{bd.lo}-{bd.hi}: {raw.Band[b, i]:0.0}")));
            Console.WriteLine($"{"config",-28} " + string.Join(" ", Bands.Select(bd => $"{bd.lo + "-" + bd.hi,7}")));
            foreach (var r in rs.Skip(1))
                Console.WriteLine($"{r.Name,-28} " + string.Join(" ", Enumerable.Range(0, Bands.Length).Select(i => $"{100 * r.Band[b, i] / raw.Band[b, i],7:0}")));
        }
    }
}







