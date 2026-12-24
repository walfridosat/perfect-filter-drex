using System.Globalization;
using System.Text;

namespace StabLab;

// Raw tablet reports from a Drex v2 CSV log ('i' rows), split into strokes (pen in range).
public sealed class Log
{
    public double[] T, X, Y;          // arrival ms, counts
    public List<(int s, int e)> Strokes = new();
    public string Name;

    public static Log Load(string path, long maxReports = long.MaxValue, double skipMs = 0, double takeMs = double.MaxValue)
    {
        var t = new List<double>(1 << 20); var x = new List<double>(1 << 20); var y = new List<double>(1 << 20);
        var C = CultureInfo.InvariantCulture;
        double t0 = double.NaN;
        using (var sr = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20), Encoding.UTF8, false, 1 << 20))
        {
            sr.ReadLine();
            string line;
            while ((line = sr.ReadLine()) != null)
            {
                if (line.Length < 8 || line[0] != 'i') continue;
                int c1 = line.IndexOf(',', 2); if (c1 < 0) continue;
                int c2 = line.IndexOf(',', c1 + 1); if (c2 < 0) continue;
                int c3 = line.IndexOf(',', c2 + 1); if (c3 < 0) continue;
                if (!double.TryParse(line.AsSpan(2, c1 - 2), NumberStyles.Float, C, out double tt)) continue;
                if (!double.TryParse(line.AsSpan(c1 + 1, c2 - c1 - 1), NumberStyles.Float, C, out double xx)) continue;
                if (!double.TryParse(line.AsSpan(c2 + 1, c3 - c2 - 1), NumberStyles.Float, C, out double yy)) continue;
                if (double.IsNaN(t0)) t0 = tt;
                if (tt - t0 < skipMs) continue;
                if (tt - t0 > skipMs + takeMs) break;
                t.Add(tt); x.Add(xx); y.Add(yy);
                if (t.Count >= maxReports) break;
            }
        }
        var log = new Log { T = t.ToArray(), X = x.ToArray(), Y = y.ToArray(), Name = Path.GetFileNameWithoutExtension(path) };
        int start = 0;
        for (int k = 1; k <= log.T.Length; k++)
        {
            if (k < log.T.Length && log.T[k] - log.T[k - 1] <= 25.0) continue;
            if (k - start >= 2) log.Strokes.Add((start, k));
            start = k;
        }
        return log;
    }

    public double Seconds
    {
        get { double s = 0; foreach (var (a, b) in Strokes) s += T[b - 1] - T[a]; return s / 1000.0; }
    }
}

public static class Fft
{
    // In-place radix-2 complex FFT.
    public static void Transform(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    double ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
                }
            }
        }
    }
}
