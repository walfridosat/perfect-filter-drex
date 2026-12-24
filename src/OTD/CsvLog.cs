using System.Globalization;
using System.Numerics;
using System.Text;
using PerfectFilterAdaptive.Core;

namespace PerfectFilterAdaptive.OTD;

// Diagnostics log. The real-time side only copies a struct into a preallocated
// ring; a background thread formats rows straight into a char buffer, so neither
// side allocates per row. Rows are dropped (and counted) if the writer falls behind.
sealed class CsvLog : IDisposable
{
    const int Capacity = 1 << 14;

    struct Row
    {
        public byte Kind; // 0 = input report, 1 = output tick
        public double Time, X, Y, Clock, Period, SigmaX, SigmaY, ColourX, ColourY, Disagreement, Motion;
        public long Outliers;
    }

    readonly Row[] rows = new Row[Capacity];
    readonly object gate = new();
    long written, read, dropped;
    readonly Thread thread;
    volatile bool stopping;
    readonly string path;

    CsvLog(string path)
    {
        this.path = path;
        thread = new Thread(WriterLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "PerfectFilterAdaptive CSV" };
        thread.Start();
    }

    public static CsvLog? Start()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenTabletDriver", "PerfectFilterAdaptiveLogs");
            Directory.CreateDirectory(dir);
            return new CsvLog(Path.Combine(dir, $"adaptive-{DateTime.Now:yyyyMMdd-HHmmss}.csv"));
        }
        catch { return null; }
    }

    public void Input(double time, Vector2 raw, AdaptiveEstimator est)
    {
        lock (gate)
        {
            if (written - read >= Capacity) { dropped++; return; }
            ref var r = ref rows[written++ % Capacity];
            r.Kind = 0; r.Time = time; r.X = raw.X; r.Y = raw.Y;
            r.Clock = est.Clock.NewestMs; r.Period = est.Clock.PeriodMs;
            r.SigmaX = est.SigmaX; r.SigmaY = est.SigmaY; r.ColourX = est.NoiseColourX; r.ColourY = est.NoiseColourY;
            r.Disagreement = est.Disagreement; r.Motion = est.Motion; r.Outliers = est.Outliers;
        }
    }

    public void Output(double time, Vector2 output, AdaptiveEstimator? est)
    {
        lock (gate)
        {
            if (written - read >= Capacity) { dropped++; return; }
            ref var r = ref rows[written++ % Capacity];
            r.Kind = 1; r.Time = time; r.X = output.X; r.Y = output.Y;
            r.Clock = est?.Clock.NewestMs ?? double.NaN; r.Period = double.NaN;
            r.SigmaX = r.SigmaY = r.ColourX = r.ColourY = r.Disagreement = double.NaN;
            r.Motion = est?.Motion ?? double.NaN; r.Outliers = 0;
        }
    }

    void WriterLoop()
    {
        try
        {
            using var w = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 16);
            w.WriteLine("kind,time_ms,x,y,clock_ms,period_ms,sigma_x,sigma_y,colour_x,colour_y,disagreement,motion,outliers,dropped");
            var batch = new Row[1024];
            var line = new char[512];
            while (true)
            {
                int n; long droppedNow;
                lock (gate)
                {
                    n = (int)Math.Min(batch.Length, written - read);
                    for (int i = 0; i < n; i++) batch[i] = rows[(read + i) % Capacity];
                    read += n; droppedNow = dropped;
                }
                for (int i = 0; i < n; i++) w.Write(line, 0, Format(batch[i], droppedNow, line));
                if (n < batch.Length)
                {
                    w.Flush();
                    if (stopping) break;
                    Thread.Sleep(50);
                }
            }
        }
        catch { /* Diagnostics must never take the driver down. */ }
    }

    static int Format(in Row r, long dropped, Span<char> buf)
    {
        int p = 0;
        void Num(double v, Span<char> b, ref int pos)
        {
            if (double.IsNaN(v)) { b[pos++] = 'N'; b[pos++] = 'a'; b[pos++] = 'N'; }
            else { v.TryFormat(b[pos..], out int c, "0.####", CultureInfo.InvariantCulture); pos += c; }
            b[pos++] = ',';
        }
        buf[p++] = r.Kind == 0 ? 'i' : 'o'; buf[p++] = ',';
        Num(r.Time, buf, ref p); Num(r.X, buf, ref p); Num(r.Y, buf, ref p); Num(r.Clock, buf, ref p); Num(r.Period, buf, ref p);
        Num(r.SigmaX, buf, ref p); Num(r.SigmaY, buf, ref p); Num(r.ColourX, buf, ref p); Num(r.ColourY, buf, ref p);
        Num(r.Disagreement, buf, ref p); Num(r.Motion, buf, ref p);
        r.Outliers.TryFormat(buf[p..], out int c1, default, CultureInfo.InvariantCulture); p += c1; buf[p++] = ',';
        dropped.TryFormat(buf[p..], out int c2, default, CultureInfo.InvariantCulture); p += c2;
        buf[p++] = '\n';
        return p;
    }

    public void Dispose()
    {
        stopping = true;
        thread.Join(500);
    }
}
