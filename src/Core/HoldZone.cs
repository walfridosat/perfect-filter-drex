using System.Runtime.CompilerServices;

namespace PerfectFilterAdaptive.Core;

// Tremor-adaptive hold zone with Bode-free raw boxcar onset release (15/12/2026, LFBoxZone).
//
// Why the v1 speed-only zone lagged 2-6 ms on the first 1-3 px:
//   1. KernelBank with Latency=0 clamped TryEvaluate(now - 3 ms) to -1 sample, underestimating speed by 2.4x.
//   2. Both extreme Order-3 kernels reproduce constant acceleration, so estimator Disagreement is blind (~0.97 sigma)
//      during the first 1.7 px of a jump, while Order-3 endpoint Bode peaking (+51% at 18-20 Hz) amplifies still tremor.
//   3. Keeping a fixed 4-count leash during calm periods forced delicate slow starts (1.1 px) to travel 4+ counts first.
//
// How this version resolves it (zero heap allocation per sample):
//   - Raw reports feed a 128-sample ring buffer (PushRaw). Seven 8-ms block means over 8..63 ms ago isolate the true
//     6-25 Hz hand tremor RMS (spreadLF), rejecting 1 kHz white sensor noise by sqrt(8).
//   - Right after a jump landing or in a shaky hold (spreadLF >= 2.1 counts), the radius scales up to HoldRadius
//     (e.g. 47 um = 4.7 counts) to absorb landing bounce and stationary tremor.
//   - Once the hand is truly calm (spreadLF <= 1.0 count), the radius tightens to ~40% of HoldRadius (~1.9 counts) and
//     a calm-normalized boxcar z-score releases delicate slow starts 5 ms earlier.
//   - For fast jump starts, a causal raw boxcar shift (mean of newest 4 raw reports minus 8..23 ms ago, gated by
//     outward motion from the cursor) detects 1.7 px starts at >4x SNR without Bode peaking and collapses the zone
//     immediately.
public sealed class HoldZone
{
    public const double SpeedSpanMs = 3.0;    // speed = (estimate(now) - estimate(now - span)) / span
    public const double SpeedTauMs = 0.8;     // exponential smoothing of that speed
    public const double RegrowTauMs = 14.0;   // how fast the zone re-forms after a move
    const double MinHoldRatio = 1.9 / 4.7;    // calm radius / shaky-or-landing radius
    const double SpdLoRatio = 0.24 / 0.68;    // speed fade start as fraction of FadeSpeed
    const double SideStartRatio = 0.28 / 0.68;
    const double BoxScaleLo = 1.35, BoxScaleHi = 2.15;

    public double HoldRadius { get; set; }
    public double SideRadius { get; set; }
    public double FadeSpeed { get; set; } = 0.68;
    public double CountsPerMm { get; set; } = 100.0;
    public bool Enabled => HoldRadius > 0 || SideRadius > 0;

    readonly double[] rxBuf = new double[128], ryBuf = new double[128];
    readonly double[] bkx = new double[7], bky = new double[7];
    int rHead, rCount;

    double cx, cy, vx, vy, r, lastT;
    bool init;

    public void Reset()
    {
        init = false;
        rHead = 0;
        rCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushRaw(double rawX, double rawY)
    {
        rxBuf[rHead] = rawX;
        ryBuf[rHead] = rawY;
        rHead = (rHead + 1) & 127;
        if (rCount < 128) rCount++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Smooth(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    // (x, y): the estimate at nowMs, replaced by the cursor position. (qx, qy): the estimate at nowMs - SpeedSpanMs.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Apply(double nowMs, ref double x, ref double y, double qx, double qy)
    {
        if (!init)
        {
            cx = x; cy = y; vx = vy = 0; r = 0; lastT = nowMs; init = true;
            return;
        }
        double dt = nowMs - lastT;
        if (dt <= 0) { x = cx; y = cy; return; }
        lastT = nowMs;

        double a = 1.0 - Math.Exp(-dt / SpeedTauMs);
        vx += a * ((x - qx) / SpeedSpanMs - vx);
        vy += a * ((y - qy) / SpeedSpanMs - vy);
        double s = Math.Sqrt(vx * vx + vy * vy);

        double r0 = HoldRadius;
        double boxRelease = 0.0;
        if (HoldRadius > 0 && rCount >= 72)
        {
            double scale = Math.Max(0.1, CountsPerMm / 100.0);
            double fx = 0, fy = 0;
            for (int i = 0; i < 4; i++)
            {
                int idx = (rHead - 1 - i) & 127;
                fx += rxBuf[idx];
                fy += ryBuf[idx];
            }
            fx *= 0.25; fy *= 0.25;

            double mx = 0, my = 0;
            for (int b = 0; b < 7; b++)
            {
                double sx = 0, sy = 0;
                int baseOff = 8 + (b << 3);
                for (int j = 0; j < 8; j++)
                {
                    int idx = (rHead - 1 - (baseOff + j)) & 127;
                    sx += rxBuf[idx];
                    sy += ryBuf[idx];
                }
                double bxVal = sx * 0.125, byVal = sy * 0.125;
                bkx[b] = bxVal; bky[b] = byVal;
                mx += bxVal; my += byVal;
            }
            mx *= 1.0 / 7.0; my *= 1.0 / 7.0;

            double varSum = 0;
            for (int b = 0; b < 7; b++)
            {
                double dx0 = bkx[b] - mx, dy0 = bky[b] - my;
                varSum += dx0 * dx0 + dy0 * dy0;
            }
            double spreadLF = Math.Sqrt(varSum * (1.0 / 7.0));
            double spreadLo = 1.00 * scale, spreadHi = 2.10 * scale;
            double act = Smooth((spreadLF - spreadLo) / Math.Max(0.15 * scale, spreadHi - spreadLo));
            double rMin = HoldRadius * MinHoldRatio;
            r0 = rMin + (HoldRadius - rMin) * act;

            double nbx = 0.5 * (bkx[0] + bkx[1]), nby = 0.5 * (bky[0] + bky[1]);
            double cbx = 0.25 * (bkx[1] + bkx[2] + bkx[3] + bkx[4]);
            double cby = 0.25 * (bky[1] + bky[2] + bky[3] + bky[4]);

            double cdx = fx - cx, cdy = fy - cy;
            double cdist = Math.Sqrt(cdx * cdx + cdy * cdy);

            // Fast jump start release against 8..23 ms raw boxcar (zero Bode peaking)
            double fdx = fx - nbx, fdy = fy - nby;
            double flen = Math.Sqrt(fdx * fdx + fdy * fdy);
            double effFast = (fdx * cdx + fdy * cdy > 0.0) ? Math.Min(flen, 1.85 * cdist) : 0.0;
            double fastLo = 3.40 * scale, fastHi = 4.80 * scale;
            double relFastBox = Smooth((effFast - fastLo) / Math.Max(0.2 * scale, fastHi - fastLo));

            // Calm-normalized slow start release against 16..47 ms anchor
            double sdx = fx - cbx, sdy = fy - cby;
            double slen = Math.Sqrt(sdx * sdx + sdy * sdy);
            double effSlow = (sdx * cdx + sdy * cdy > 0.0) ? Math.Min(slen, 1.85 * cdist) : 0.0;
            double zSlow = effSlow / Math.Max(0.85 * scale, spreadLF);
            double relSlowBox = (1.0 - 0.85 * act) * Smooth((zSlow - BoxScaleLo) / (BoxScaleHi - BoxScaleLo));

            boxRelease = Math.Max(relFastBox, relSlowBox);
        }

        double fade = Math.Max(1e-6, FadeSpeed);
        double spdLo = SpdLoRatio * fade;
        double spdRelease = Smooth((s - spdLo) / Math.Max(1e-6, fade - spdLo));
        double release = Math.Max(boxRelease, spdRelease);

        double target = r0 * (1.0 - release);
        if (target < r) r = target;
        else r += (1.0 - Math.Exp(-dt / RegrowTauMs)) * (target - r);

        double ex = x - cx, ey = y - cy;   // pen relative to cursor
        double sideFrom = SideStartRatio * fade;
        if (SideRadius > 0 && s > sideFrom)
        {
            double ux = vx / s, uy = vy / s;
            double lon = ex * ux + ey * uy, lat = -ex * uy + ey * ux;
            double rl = Math.Max(r, SideRadius * Smooth((s - sideFrom) / Math.Max(1e-6, sideFrom)));
            lon = Math.Clamp(lon, -r, r);
            lat = Math.Clamp(lat, -rl, rl);
            cx = x - (lon * ux - lat * uy);
            cy = y - (lon * uy + lat * ux);
        }
        else
        {
            double d = Math.Sqrt(ex * ex + ey * ey);
            if (d > r) { double k = r / d; cx = x - ex * k; cy = y - ey * k; }
        }
        x = cx; y = cy;
    }
}
