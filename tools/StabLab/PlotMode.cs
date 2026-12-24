namespace StabLab;

public static class PlotMode
{
    // Path plot (screen pixels) and x(t) plot of one stretch of play, raw vs. configs.
    public static void Run(Dictionary<string, string> kv)
    {
        var log = Program.LoadArg();
        var strokes = Eval.Prepare(log);
        double G(string k, double d) => kv.TryGetValue(k, out var v) ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : d;
        Console.WriteLine("strokes (s): " + string.Join(" ", strokes.Select((st, i) => $"{i}:{(st.T[^1] - st.T[0]) / 1000:0}")));
        int si = (int)G("stroke", 0);
        var s = strokes[Math.Min(si, strokes.Count - 1)];
        double t0 = s.T[0] + G("at", 10) * 1000, dur = G("dur", 1000);
        double pxPerCount = 1920.0 / 3440.0;
        var cfgs = new List<(string name, IStab f, (byte, byte, byte) col)>();
        (byte, byte, byte)[] cols = { (30, 90, 220), (220, 40, 40), (20, 150, 60), (160, 60, 200) };
        int ci = 0;
        foreach (var item in (kv.TryGetValue("cfg", out var cs) ? cs : "base|").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('|', 2);
            var d = (parts.Length > 1 ? parts[1] : "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(a => a.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
            cfgs.Add((parts[0], Stabilizers.Make(d, parts[0]), cols[ci++ % cols.Length]));
        }
        var outs = cfgs.Select(c => Eval.Simulate(c.f, s)).ToList();
        int i0 = (int)((t0 - s.T[0]) / Eval.Step), i1 = (int)((t0 + dur - s.T[0]) / Eval.Step);
        i1 = Math.Min(i1, outs[0].T.Length - 1);
        int k0 = s.IndexAt(t0), k1 = s.IndexAt(t0 + dur);

        // ---- path plot in screen pixels
        double zoom = G("zoom", 2);
        double minx = double.MaxValue, maxx = double.MinValue, miny = double.MaxValue, maxy = double.MinValue;
        for (int k = k0; k <= k1; k++) { minx = Math.Min(minx, s.X[k]); maxx = Math.Max(maxx, s.X[k]); miny = Math.Min(miny, s.Y[k]); maxy = Math.Max(maxy, s.Y[k]); }
        int W = (int)Math.Min(2400, (maxx - minx) * pxPerCount * zoom + 80), H = (int)Math.Min(1600, (maxy - miny) * pxPerCount * zoom + 80);
        var cv = new Canvas(W, H);
        double X(double x) => 40 + (x - minx) * pxPerCount * zoom;
        double Y(double y) => 40 + (y - miny) * pxPerCount * zoom;
        // circle-size reference: CS4 radius 82 px at 1080p
        for (int a = 0; a < 720; a++) { double th = a * Math.PI / 360; cv.Dot(40 + 82 * zoom + 82 * zoom * Math.Cos(th), H - 40 - 82 * zoom + 82 * zoom * Math.Sin(th), (200, 200, 200)); }
        for (int k = k0 + 1; k <= k1; k++) cv.Line(X(s.X[k - 1]), Y(s.Y[k - 1]), X(s.X[k]), Y(s.Y[k]), (150, 150, 150), 0.8);
        for (int c = 0; c < cfgs.Count; c++)
        {
            var o = outs[c];
            for (int i = i0 + 1; i <= i1; i++) cv.Line(X(o.X[i - 1]), Y(o.Y[i - 1]), X(o.X[i]), Y(o.Y[i]), cfgs[c].col, 0.9);
        }
        string dir = kv.TryGetValue("out", out var od) ? od : ".";
        string tag = kv.TryGetValue("tag", out var tg) ? tg : "plot";
        cv.Save(Path.Combine(dir, tag + "-path.png"));

        // ---- x(t) and y(t) stacked, counts → screen px, time axis 1 ms = tx px
        double tx = G("tx", 2);
        int TW = (int)(dur * tx) + 80;
        foreach (int axis in new[] { 0, 1 })
        {
            double lo = double.MaxValue, hi = double.MinValue;
            for (int k = k0; k <= k1; k++) { double v = axis == 0 ? s.X[k] : s.Y[k]; lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
            double vz = G("vzoom", 3);
            int TH = (int)Math.Min(1400, (hi - lo) * pxPerCount * vz + 60);
            var cvt = new Canvas(TW, TH);
            double TX(double t) => 40 + (t - t0) * tx;
            double TY(double v) => 30 + (hi - v) * pxPerCount * vz;
            for (int k = k0; k <= k1; k++) cvt.Dot(TX(s.T[k]), TY(axis == 0 ? s.X[k] : s.Y[k]), (120, 120, 120), 1, 1);
            for (int c = 0; c < cfgs.Count; c++)
            {
                var o = outs[c];
                for (int i = i0 + 1; i <= i1; i++)
                    cvt.Line(TX(o.T[i - 1]), TY(axis == 0 ? o.X[i - 1] : o.Y[i - 1]), TX(o.T[i]), TY(axis == 0 ? o.X[i] : o.Y[i]), cfgs[c].col, 0.9);
            }
            cvt.Save(Path.Combine(dir, tag + (axis == 0 ? "-x.png" : "-y.png")));
        }
        Console.WriteLine($"stroke {si}: {s.T.Length} reports, plotted {dur} ms from {(t0 - s.T[0]) / 1000:0.0} s; legend: gray=raw, " + string.Join(", ", cfgs.Select((c, i) => $"{c.name}={new[] { "blue", "red", "green", "purple" }[i % 4]}")));
    }
}
