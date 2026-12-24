using System.Runtime.CompilerServices;

namespace PerfectFilterAdaptive.Core;

// Real-time trajectory estimator. Push() is called per tablet report, Evaluate()
// per output tick. Neither allocates: history lives in a mirrored ring buffer so
// the newest n samples are always one contiguous span for the kernel dot products.
public sealed class AdaptiveEstimator
{
    // Noise is estimated from third differences, which cancel any locally quadratic
    // motion: for white noise E|d3| = sqrt(20) * sqrt(2/pi) * sigma.
    const double D3AbsToSigma = 1.0 / 3.5682482323055424;
    const double NoiseTimeConstantMs = 1500.0;
    const double MinimumSigma = 0.85; // physical EMR + quantization floor (~1.3-1.6 counts stationary on CTL-472)
    const double OutlierAbsoluteFloor = 2.0;
    const int MaxPendingOutliers = 2;
    const double AnchorTimeConstantMs = 60.0;
    const double QuietHoldMs = 50.0;
    const double CalibrationTimeConstantMs = 3000.0;
    const double MaxNoiseColour = 6.0;

    readonly EstimatorOptions options;
    KernelBank bank;
    readonly SampleClock clock;

    double[] bx = Array.Empty<double>(), by = Array.Empty<double>();
    int capacity, head, count;

    double d3x, d3y; int noiseSamples;
    double motion; // 0 = still kernels, 1 = motion kernels
    double lastRho;

    // Noise-colour calibration of the disagreement statistic (see Calibrate).
    double anchorX, anchorY; bool anchored; int quietStreak;
    double varDx, varDy; long calibrationSamples;
    double colourX = 1, colourY = 1;

    readonly double[] pendingX = new double[MaxPendingOutliers], pendingY = new double[MaxPendingOutliers];
    int pending;
    long outlierCount;

    // Real reports appended since the last filled-in slot: the newest run (which a
    // clock rewind moves) and how many newest slots are all real.
    int run, realStreak = int.MaxValue;

    public AdaptiveEstimator(EstimatorOptions options, KernelBank bank)
    {
        this.options = options;
        this.bank = bank;
        clock = new SampleClock(bank.SampleRateHz, options.ClockLeak, options.DetectMissing, options.MissingSlack);
        SetBank(bank);
    }

    public EstimatorOptions Options => options;
    public KernelBank Bank => bank;
    public SampleClock Clock => clock;
    public int Count => count;
    public double Motion => motion;
    public double Disagreement => lastRho;
    public double SigmaX => SigmaFrom(d3x);
    public double SigmaY => SigmaFrom(d3y);
    public long Outliers => outlierCount;
    public double NoiseColourX => colourX;
    public double NoiseColourY => colourY;
    public bool HasPendingOutlier => pending > 0;

    // Silence after which the pen counts as out of range. A few periods, so a burst
    // of skipped or late reports is bridged by the (bounded) prediction instead of
    // freezing the cursor.
    public double GapToleranceMs => 4.0 * clock.PeriodMs + 1.0;

    double SigmaFrom(double d3) => noiseSamples == 0 ? 1.0 : Math.Max(MinimumSigma, d3 * D3AbsToSigma);

    // Swapping banks (rate or settings change) keeps the trajectory history.
    public void SetBank(KernelBank newBank)
    {
        bank = newBank;
        int newCapacity = newBank.MaxN;
        if (newCapacity == capacity) return;
        var nx = new double[2 * newCapacity];
        var ny = new double[2 * newCapacity];
        int keep = Math.Min(count, newCapacity);
        for (int i = 0; i < keep; i++)
        {
            int age = keep - 1 - i;
            nx[i] = nx[i + newCapacity] = SampleX(age);
            ny[i] = ny[i + newCapacity] = SampleY(age);
        }
        bx = nx; by = ny; capacity = newCapacity; count = keep; head = keep % newCapacity;
    }

    public void Reset()
    {
        count = 0; head = 0; pending = 0; motion = 0; lastRho = 0;
        anchored = false; quietStreak = 0;
        run = 0; realStreak = int.MaxValue; // nothing filled since the stream started
        clock.Restart();
    }

    double SampleX(int age) => bx[(head - 1 - age + 2 * capacity) % capacity];
    double SampleY(int age) => by[(head - 1 - age + 2 * capacity) % capacity];

    void Overwrite(int age, double x, double y)
    {
        int i = (head - 1 - age + 2 * capacity) % capacity;
        bx[i] = bx[i + capacity] = x;
        by[i] = by[i + capacity] = y;
    }

    void Append(double x, double y)
    {
        bx[head] = bx[head + capacity] = x;
        by[head] = by[head + capacity] = y;
        head = (head + 1) % capacity;
        if (count < capacity) count++;
    }

    ReadOnlySpan<double> WindowX(int n) => new(bx, head + capacity - n, n);
    ReadOnlySpan<double> WindowY(int n) => new(by, head + capacity - n, n);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Push(double x, double y, double arrivalMs)
    {
        int advance = clock.OnArrival(arrivalMs, out int rewind);
        bool provisional = advance > 1 || rewind > 0;
        if (provisional) FlushPending();
        if (rewind > 0) Rewind(rewind);
        for (int i = 1; i < advance; i++) FillMissing();

        double ux = x, uy = y;
        // On a regular stream a report's slot can still move (late delivery vs
        // skipped report), so it is never judged against a prediction made for a
        // possibly wrong instant; the outlier gate only runs on irregular streams.
        if (options.OutlierThreshold > 0 && !clock.Regular) GateOutlier(ref ux, ref uy, x, y);
        else if (pending > 0) FlushPending();
        Append(ux, uy);
        run++;
        if (realStreak < int.MaxValue) realStreak++;

        UpdateNoise();
        UpdateMotion();
    }

    // A slot the firmware never reported gets the model's one-step prediction, so
    // the window stays uniform in time. Filled slots never feed the noise statistics.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void FillMissing()
    {
        double px = SampleX(0), py = SampleY(0);
        int n = Math.Min(count, bank.MaxN);
        if (n >= bank.MinN)
        {
            double level = motion * (bank.Levels - 1);
            int s0 = Math.Min((int)level, bank.Levels - 2);
            double fs = level - s0;
            px = py = 0;
            var wx = WindowX(n); var wy = WindowY(n);
            Accumulate(n, s0, 1, 1 - fs, wx, wy, ref px, ref py);
            Accumulate(n, s0 + 1, 1, fs, wx, wy, ref px, ref py);
        }
        Append(px, py);
        run = 0; realStreak = 0;
    }

    // The newest run of real reports was placed after a gap that turned out to be
    // delivery delay: slide it back over the last r filled slots.
    void Rewind(int r)
    {
        r = Math.Min(r, count - run);
        if (r <= 0) return;
        for (int age = run - 1; age >= 0; age--) Overwrite(age + r, SampleX(age), SampleY(age));
        head = (head - r + capacity) % capacity;
        count -= r;
        realStreak = run;
    }

    void FlushPending()
    {
        for (int i = 0; i < pending; i++) Overwrite(pending - 1 - i, pendingX[i], pendingY[i]);
        pending = 0;
    }

    // A report whose innovation against the one-step prediction is far beyond the
    // noise level is held back and replaced by the prediction. If the following
    // reports confirm the new position, the jump was real and the raw values are
    // restored (costing at most two samples of delay); otherwise it was a glitch.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void GateOutlier(ref double ux, ref double uy, double x, double y)
    {
        int n = Math.Min(count, bank.MaxN);
        if (n < bank.MaxN || noiseSamples < 64) { pending = 0; return; }

        int light = bank.Levels - 1;
        var k = bank.Kernel(n, light, 1);
        double px = Simd.Dot(k, WindowX(n));
        double py = Simd.Dot(k, WindowY(n));
        double spread = Math.Sqrt(1.0 + bank.NoiseGain(n, light, 1));
        double ex = (x - px) / (SigmaX * spread + OutlierAbsoluteFloor);
        double ey = (y - py) / (SigmaY * spread + OutlierAbsoluteFloor);
        double z = Math.Sqrt(ex * ex + ey * ey);

        if (z <= options.OutlierThreshold)
        {
            if (pending > 0) outlierCount += pending;
            pending = 0;
            return;
        }
        if (pending < MaxPendingOutliers)
        {
            pendingX[pending] = x; pendingY[pending] = y; pending++;
            ux = px; uy = py;
            return;
        }
        // Still far from the prediction: a genuine change of motion. Restore.
        for (int i = 0; i < pending; i++) Overwrite(pending - 1 - i, pendingX[i], pendingY[i]);
        pending = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void UpdateNoise()
    {
        if (count < 4 || realStreak < 4) return;
        double dx = SampleX(0) - 3 * SampleX(1) + 3 * SampleX(2) - SampleX(3);
        double dy = SampleY(0) - 3 * SampleY(1) + 3 * SampleY(2) - SampleY(3);
        dx = Math.Abs(dx); dy = Math.Abs(dy);
        if (noiseSamples < 64)
        {
            // Plain running mean while warming up, so the first estimate is unbiased.
            noiseSamples++;
            d3x += (dx - d3x) / noiseSamples;
            d3y += (dy - d3y) / noiseSamples;
            return;
        }
        // Skip updating sensor noise when resting untouched on an exact integer count (0 d3 decay)
        // or during high-jerk active jumps (motion > 0.85) where third differences reflect hand jerk.
        if (dx == 0.0 && dy == 0.0) return;
        if (motion > 0.85) return;
        // Clip so glitches and rare violent motion cannot inflate the noise floor.
        double alpha = 1.0 - Math.Exp(-clock.PeriodMs / NoiseTimeConstantMs);
        d3x += alpha * (Math.Min(dx, 4 * d3x + 1) - d3x);
        d3y += alpha * (Math.Min(dy, 4 * d3y + 1) - d3y);
    }

    // Both extreme estimators reproduce constant-acceleration motion exactly, so
    // they disagree beyond the noise only when the motion has structure the still
    // kernels cannot follow (a jump starting, stopping or turning). The z-score of
    // that disagreement drives the blend toward the motion kernels.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void UpdateMotion()
    {
        int n = Math.Min(count, bank.MaxN);
        if (n < bank.MinN) { motion = 1; return; }
        var ks = bank.Kernel(n, 0, 0);
        var km = bank.Kernel(n, bank.Levels - 1, 0);
        var wx = WindowX(n); var wy = WindowY(n);
        double sx = Simd.Dot(ks, wx), sy = Simd.Dot(ks, wy);
        double dx = sx - Simd.Dot(km, wx);
        double dy = sy - Simd.Dot(km, wy);
        double g = Math.Sqrt(bank.DisagreementGain(n));
        // Filled slots near the newest end carry no noise and would bias the calibration.
        if (realStreak >= 8) Calibrate(sx, sy, dx, dy, g);
        double zx = dx / (SigmaX * colourX * g), zy = dy / (SigmaY * colourY * g);
        lastRho = Math.Sqrt(zx * zx + zy * zy);

        double hi = options.MotionThreshold;
        double lo = Math.Max(0.0, hi - Math.Max(0.1, options.MotionRamp));
        double t = Math.Clamp((lastRho - lo) / (hi - lo), 0.0, 1.0);
        double target = t * t * (3 - 2 * t);
        double tau = target > motion ? options.AttackMs : options.ReleaseMs;
        double a = tau <= 0 ? 1.0 : 1.0 - Math.Exp(-clock.PeriodMs / tau);
        motion += a * (target - motion);
    }

    // The third-difference noise estimate assumes white noise. If the sensor noise
    // is correlated, more of it lands in the band the disagreement test watches and
    // the test would fire on noise alone. Whenever the pen is verifiably at rest
    // (the still estimate stays near its own slow average for a while), the actual
    // disagreement variance is measured and the white-noise prediction is scaled up
    // to match. The factor only ever makes the test less sensitive (>= 1).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void Calibrate(double sx, double sy, double dx, double dy, double g)
    {
        if (!anchored) { anchorX = sx; anchorY = sy; anchored = true; quietStreak = 0; return; }
        double period = clock.PeriodMs;
        double a = 1.0 - Math.Exp(-period / AnchorTimeConstantMs);
        anchorX += a * (sx - anchorX);
        anchorY += a * (sy - anchorY);
        double ex = sx - anchorX, ey = sy - anchorY;
        double radius = 3.0 + 3.0 * Math.Max(SigmaX * colourX, SigmaY * colourY);
        bool quiet = noiseSamples >= 64 && ex * ex + ey * ey < radius * radius;
        quietStreak = quiet ? quietStreak + 1 : 0;
        if (quietStreak * period < QuietHoldMs) return;

        calibrationSamples++;
        double w = calibrationSamples < 256 ? 1.0 / calibrationSamples : 1.0 - Math.Exp(-period / CalibrationTimeConstantMs);
        varDx += w * (dx * dx - varDx);
        varDy += w * (dy * dy - varDy);
        if (calibrationSamples < 64) return;
        colourX = Math.Clamp(Math.Sqrt(varDx) / (SigmaX * g), 1.0, MaxNoiseColour);
        colourY = Math.Clamp(Math.Sqrt(varDy) / (SigmaY * g), 1.0, MaxNoiseColour);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TryEvaluate(double nowMs, out double x, out double y)
    {
        x = y = 0;
        if (count == 0) return false;
        int n = Math.Min(count, bank.MaxN);
        if (n < bank.MinN) { x = SampleX(0); y = SampleY(0); return true; }

        double period = clock.PeriodMs;
        double offset = (nowMs - options.LatencyMs - clock.NewestMs) / period;
        double maxAhead = Math.Min(bank.OffsetMax, Math.Max(0.0, options.MaxLookaheadSamples));
        // Right after the pen enters range the history is short and extrapolating a
        // fit through a handful of points mostly amplifies noise; phase it in.
        int full = Math.Max(bank.MinN + 1, bank.MaxN / 2);
        if (n < full) maxAhead *= (double)(n - bank.MinN) / (full - bank.MinN);
        offset = Math.Clamp(offset, Math.Max(bank.OffsetMin, -(n - 1)), maxAhead);

        int o0 = (int)Math.Floor(offset);
        if (o0 >= bank.OffsetMax) o0 = bank.OffsetMax - 1;
        double fo = offset - o0;

        double level = motion * (bank.Levels - 1);
        int s0 = Math.Min((int)level, bank.Levels - 2);
        double fs = level - s0;

        var wx = WindowX(n); var wy = WindowY(n);
        Accumulate(n, s0, o0, (1 - fs) * (1 - fo), wx, wy, ref x, ref y);
        Accumulate(n, s0, o0 + 1, (1 - fs) * fo, wx, wy, ref x, ref y);
        Accumulate(n, s0 + 1, o0, fs * (1 - fo), wx, wy, ref x, ref y);
        Accumulate(n, s0 + 1, o0 + 1, fs * fo, wx, wy, ref x, ref y);
        return true;
    }

    void Accumulate(int n, int level, int offset, double weight, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy, ref double x, ref double y)
    {
        if (weight == 0) return;
        var k = bank.Kernel(n, level, offset);
        x += weight * Simd.Dot(k, wx);
        y += weight * Simd.Dot(k, wy);
    }
}
