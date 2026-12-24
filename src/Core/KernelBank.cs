using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PerfectFilterAdaptive.Core;

// Precomputed linear estimators. For a window of n samples (oldest first, newest
// at index n-1) and a smoothness level s, the kernel for grid offset o returns the
// Whittaker-Henderson estimate of the trajectory at index n-1+o:
//
//     z = argmin  sum_{i<n} (x_i - z_i)^2  +  mu_s * || D_m z ||^2
//
// where z also spans OffsetMax samples past the newest one. That is the MAP
// estimate of an m-fold integrated random walk observed in white noise, i.e. the
// fixed-interval Kalman smoother, so every kernel reproduces polynomials of degree
// < m exactly: constant velocity (m>=2) or acceleration (m>=3) has zero lag at any
// latency, including the extrapolated offsets. Building happens off the real-time
// path; at runtime each estimate is one dot product per axis.
public sealed class KernelBank
{
    public double SampleRateHz { get; }
    public int Order { get; }
    public int MaxN { get; }
    public int MinN { get; }
    public int Levels { get; }
    public int OffsetMin { get; }
    public int OffsetMax { get; }
    public double[] CutoffHz { get; }

    readonly double[][] kernels;
    readonly double[] noiseGain;
    readonly double[] disagreementGain;

    int GridCount => OffsetMax - OffsetMin + 1;
    int Index(int n, int level, int offset) => ((n - MinN) * Levels + level) * GridCount + (offset - OffsetMin);

    public ReadOnlySpan<double> Kernel(int n, int level, int offset) => kernels[Index(n, level, offset)];
    public double NoiseGain(int n, int level, int offset) => noiseGain[Index(n, level, offset)];

    // ||h_still - h_motion||^2 at the newest sample: the white-noise variance of the
    // difference between the two extreme estimates, used to normalize disagreement.
    public double DisagreementGain(int n) => disagreementGain[n - MinN];

    KernelBank(double rate, int order, int maxN, int levels, int offsetMin, int offsetMax, double[] cutoffs)
    {
        SampleRateHz = rate; Order = order; MaxN = maxN; MinN = order + 1; Levels = levels;
        OffsetMin = offsetMin; OffsetMax = offsetMax; CutoffHz = cutoffs;
        int count = (maxN - MinN + 1) * levels * GridCount;
        kernels = new double[count][];
        noiseGain = new double[count];
        disagreementGain = new double[maxN - MinN + 1];
    }

    public static int WindowSamples(EstimatorOptions o, double rateHz) =>
        Math.Max(o.Order + 2, (int)Math.Round(rateHz * Math.Clamp(o.WindowMs, 10.0, 500.0) / 1000.0));

    public static KernelBank Build(EstimatorOptions o, double rateHz)
    {
        int order = Math.Clamp(o.Order, 1, 6);
        int levels = Math.Clamp(o.StrengthLevels, 2, 32);
        int maxN = WindowSamples(o, rateHz);
        int latencySamples = (int)Math.Ceiling(Math.Clamp(o.LatencyMs, 0.0, 50.0) * rateHz / 1000.0);
        // Always precompute at least 8 interior sample offsets so backward velocity spans
        // (such as HoldZone's now - 3 ms evaluation) are never clamped to -1 when LatencyMs is 0.
        int offsetMin = -Math.Min(maxN - 1, Math.Max(8, latencySamples + 1));
        int offsetMax = Math.Max(1, (int)Math.Ceiling(Math.Max(0.0, o.MaxLookaheadSamples)));

        double nyquist = 0.5 * rateHz;
        double still = Math.Clamp(o.StillCutoffHz, 0.5, 0.95 * nyquist);
        double motion = Math.Clamp(o.MotionCutoffHz, still, 0.95 * nyquist);
        var cutoffs = new double[levels];
        var mu = new double[levels];
        for (int s = 0; s < levels; s++)
        {
            cutoffs[s] = still * Math.Pow(motion / still, s / (double)(levels - 1));
            // Interior response is 1 / (1 + mu * (2 sin(w/2))^(2m)); -3 dB at the cutoff.
            double w = 2.0 * Math.Sin(Math.PI * cutoffs[s] / rateHz);
            mu[s] = 1.0 / Math.Pow(w, 2 * order);
        }

        var bank = new KernelBank(rateHz, order, maxN, levels, offsetMin, offsetMax, cutoffs);
        int maxM = maxN + offsetMax;
        var dtd = new double[maxM * maxM];
        var a = new double[maxM * maxM];
        var rhs = new double[maxM];
        var h = new double[maxM];
        var r = new double[maxM];
        var stencil = DifferenceStencil(order);

        for (int n = bank.MinN; n <= maxN; n++)
        {
            int m = n + offsetMax;
            BuildDifferenceNormal(dtd, m, stencil);
            for (int s = 0; s < levels; s++)
            {
                for (int i = 0; i < m * m; i++) a[i] = mu[s] * dtd[i];
                for (int i = 0; i < n; i++) a[i * m + i] += 1.0;
                var chol = (double[])a.Clone();
                if (!Cholesky(chol, m)) throw new InvalidOperationException($"Kernel system not positive definite (n={n}, level={s}).");

                for (int off = offsetMin; off <= offsetMax; off++)
                {
                    int g = Math.Max(0, n - 1 + off);
                    Array.Clear(rhs, 0, m); rhs[g] = 1.0;
                    CholeskySolve(chol, m, rhs, h);
                    // One step of iterative refinement: heavy smoothing makes the
                    // system stiff (mu up to ~1e7) and the moments must stay exact.
                    for (int i = 0; i < m; i++)
                    {
                        double acc = rhs[i];
                        for (int j = 0; j < m; j++) acc -= a[i * m + j] * h[j];
                        r[i] = acc;
                    }
                    CholeskySolve(chol, m, r, r);
                    var kernel = new double[n];
                    double gain = 0;
                    for (int j = 0; j < n; j++) { kernel[j] = h[j] + r[j]; gain += kernel[j] * kernel[j]; }
                    int idx = bank.Index(n, s, off);
                    bank.kernels[idx] = kernel;
                    bank.noiseGain[idx] = gain;
                }
            }
            var still0 = bank.Kernel(n, 0, 0);
            var motion0 = bank.Kernel(n, levels - 1, 0);
            double d = 0;
            for (int j = 0; j < n; j++) { double v = still0[j] - motion0[j]; d += v * v; }
            bank.disagreementGain[n - bank.MinN] = Math.Max(d, 1e-12);
        }
        return bank;
    }

    static double[] DifferenceStencil(int order)
    {
        // Coefficients of the forward difference of the given order: (-1)^(m-j) C(m,j).
        var c = new double[order + 1];
        double binom = 1;
        for (int j = 0; j <= order; j++)
        {
            c[j] = ((order - j) % 2 == 0 ? 1.0 : -1.0) * binom;
            binom = binom * (order - j) / (j + 1);
        }
        return c;
    }

    static void BuildDifferenceNormal(double[] dtd, int m, double[] stencil)
    {
        Array.Clear(dtd, 0, m * m);
        int w = stencil.Length;
        for (int row = 0; row + w <= m; row++)
            for (int a = 0; a < w; a++)
                for (int b = 0; b < w; b++)
                    dtd[(row + a) * m + row + b] += stencil[a] * stencil[b];
    }

    static bool Cholesky(double[] a, int m)
    {
        for (int j = 0; j < m; j++)
        {
            double d = a[j * m + j];
            for (int k = 0; k < j; k++) d -= a[j * m + k] * a[j * m + k];
            if (!(d > 0)) return false;
            d = Math.Sqrt(d);
            a[j * m + j] = d;
            for (int i = j + 1; i < m; i++)
            {
                double v = a[i * m + j];
                for (int k = 0; k < j; k++) v -= a[i * m + k] * a[j * m + k];
                a[i * m + j] = v / d;
            }
        }
        return true;
    }

    static void CholeskySolve(double[] l, int m, double[] b, double[] x)
    {
        if (!ReferenceEquals(b, x)) Array.Copy(b, x, m);
        for (int i = 0; i < m; i++)
        {
            double v = x[i];
            for (int k = 0; k < i; k++) v -= l[i * m + k] * x[k];
            x[i] = v / l[i * m + i];
        }
        for (int i = m - 1; i >= 0; i--)
        {
            double v = x[i];
            for (int k = i + 1; k < m; k++) v -= l[k * m + i] * x[k];
            x[i] = v / l[i * m + i];
        }
    }
}

public static class Simd
{
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        int n = a.Length, i = 0;
        double sum = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<double>.Count)
        {
            var va = MemoryMarshal.Cast<double, Vector<double>>(a);
            var vb = MemoryMarshal.Cast<double, Vector<double>>(b.Slice(0, n));
            var acc = Vector<double>.Zero;
            for (int k = 0; k < va.Length; k++) acc += va[k] * vb[k];
            sum = Vector.Dot(acc, Vector<double>.One);
            i = va.Length * Vector<double>.Count;
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }
}
