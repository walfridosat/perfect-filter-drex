namespace PerfectFilterAdaptive.Core;

// Recovers the tablet's own sampling clock from report arrival times.
//
// Reports are sampled on a regular device clock but reach user space on USB frame
// boundaries plus scheduling delay, so each arrival is the true sample instant plus
// a non-negative, irregular delay (up to ~1 ms of frame alignment alone at 700 Hz).
// Treating arrivals as sample times turns that delay into position error
// proportional to speed. Since the delay can only be positive, the earliest
// arrivals bound the true clock: the estimate follows a lower envelope that is
// pulled down by any early arrival and leaks upward slowly, with the period taken
// from a long baseline where the jitter averages out.
//
// The clock counts sample slots (ticks), not reports. On a regular stream (one
// report per USB frame, e.g. 1000 Hz with motion sync) a silence of whole periods
// can be reports the firmware never sent, or reports the host only delivered late.
// Each report takes the latest slot its arrival allows (MissingSlack periods of
// tolerance), which leaves provisional empty slots behind it. A report that later
// arrives ahead of the next free slot proves the ones before it were only late,
// and they slide back over those empty slots (rewind). Empty slots stay
// reversible for RewindHorizon reports; until then the slot grid is not re-fitted,
// so a late report can never drag the grid along with it. On an irregular stream
// (e.g. ~700 Hz, where reports land on 1 or 2 ms frame spacing) silences are
// ordinary and every report is the next slot.
public sealed class SampleClock
{
    const int Baseline = 512;
    const double PeriodGain = 0.02;
    const double RegularityGain = 1.0 / 256;
    const double RegularOn = 0.4, RegularOff = 0.2;
    const int MaxMissing = 6;
    const int RewindHorizon = 32;

    readonly double[] arrivals = new double[Baseline];
    readonly long[] ticksAt = new long[Baseline];
    long count, tick;
    double firstArrival, lastArrival;
    int rewindable, run;
    double regularity;
    long regularSamples;

    readonly double upwardLeak, slack;
    readonly bool detectMissing;

    public double PeriodMs { get; private set; }
    public double NewestMs { get; private set; }
    public long Samples => count;
    public long Tick => tick;
    public bool Regular { get; private set; }
    public long MissingTicks { get; private set; }
    public long Rewinds { get; private set; }

    public SampleClock(double nominalRateHz, double upwardLeak = 0.01, bool detectMissing = true, double missingSlack = 0.4)
    {
        this.upwardLeak = upwardLeak;
        this.detectMissing = detectMissing;
        slack = Math.Clamp(missingSlack, 0.05, 0.95);
        Reset(nominalRateHz);
    }

    public void Reset(double nominalRateHz)
    {
        PeriodMs = 1000.0 / nominalRateHz;
        count = 0; rewindable = 0; run = 0;
        regularity = 0; Regular = false;
    }

    // Keeps the learned period and stream type across pen lifts; only the phase restarts.
    public void Restart() { count = 0; rewindable = 0; run = 0; }

    // Returns how many slots the new report advances: 1, or more when reports are
    // missing before it. A positive rewind means the newest reports must first move
    // back that many slots, giving up provisional gap slots before them.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public int OnArrival(double arrivalMs, out int rewind)
    {
        rewind = 0;
        int advance = 1;
        if (count == 0)
        {
            firstArrival = arrivalMs;
            NewestMs = arrivalMs;
            tick = 0;
        }
        else
        {
            double interval = arrivalMs - lastArrival;
            bool inBand = Math.Abs(interval - PeriodMs) < 0.25 * PeriodMs;
            regularity += RegularityGain * ((inBand ? 1.0 : 0.0) - regularity);
            if (Regular ? regularity < RegularOff : regularity > RegularOn) { Regular = !Regular; regularSamples = 0; }
            // On a regular stream the period is the median of ordinary intervals,
            // independent of which slots are judged missing: counting slots would
            // let a few misjudged slots shorten the period, which then makes more
            // silences look like gaps.
            if (Regular && inBand)
            {
                regularSamples++;
                PeriodMs += (regularSamples < 2000 ? 2e-4 : 2e-5) * Math.Sign(interval - PeriodMs);
            }

            if (rewindable > 0 && run >= RewindHorizon) rewindable = 0; // the gap stands
            int slots = 1;
            bool burstDrain = interval < 0.5 * PeriodMs;
            if (detectMissing && Regular)
            {
                slots = (int)Math.Floor((arrivalMs - NewestMs) / PeriodMs + slack);
                if (slots <= 0 && rewindable > 0)
                {
                    rewind = Math.Min(rewindable, 1 - slots);
                    rewindable -= rewind;
                    NewestMs -= rewind * PeriodMs;
                    tick -= rewind;
                    for (int j = 1; j <= run; j++) ticksAt[(count - j) % Baseline] -= rewind;
                    Rewinds++;
                    MissingTicks -= rewind;
                }
                // While draining a delayed USB/host burst (interval << PeriodMs), each queued
                // report is the next sequential sample; never insert missing slots mid-burst.
                if (burstDrain && slots > 1) slots = 1;
            }

            if (slots >= 2 && slots <= MaxMissing + 1)
            {
                // Provisional: placed exactly on its slot, the envelope is left alone.
                advance = slots;
                NewestMs += slots * PeriodMs;
                rewindable = slots - 1;
                run = 0;
                MissingTicks += slots - 1;
            }
            else if (arrivalMs - (NewestMs + PeriodMs) > 6.0 * PeriodMs + 4.0
                     || (!burstDrain && interval >= 0.75 * PeriodMs && interval <= 2.5 * PeriodMs
                         && arrivalMs - NewestMs > (MaxMissing + 1) * PeriodMs + 1.0))
            {
                // Stall far beyond USB delivery jitter (or no burst followed an >MaxMissing gap):
                // resynchronize immediately even if rewindable was > 0.
                rewindable = 0;
                run = 0;
                NewestMs = arrivalMs;
            }
            else if (rewindable > 0)
            {
                // Slots behind this report may still move: keep the grid as it is.
                NewestMs += PeriodMs;
            }
            else
            {
                double predicted = NewestMs + PeriodMs;
                double residual = arrivalMs - predicted;
                NewestMs = residual < 0 ? arrivalMs : predicted + upwardLeak * residual;
                // A stall far longer than any plausible delivery delay means the
                // schedule assumption broke (dropped reports); resynchronize.
                if (residual > 6.0 * PeriodMs + 4.0) NewestMs = arrivalMs;
            }
            tick += advance;
        }

        lastArrival = arrivalMs;
        arrivals[count % Baseline] = arrivalMs;
        ticksAt[count % Baseline] = tick;
        count++;
        run++;

        double measured = double.NaN;
        if (count >= Baseline)
        {
            int oldest = (int)(count % Baseline);
            long span = tick - ticksAt[oldest];
            if (span > 0) measured = (arrivalMs - arrivals[oldest]) / span;
        }
        else if (count >= 32 && tick > 0) measured = (arrivalMs - firstArrival) / tick;
        if (double.IsFinite(measured) && measured > 0 && !Regular)
        {
            measured = Math.Clamp(measured, 0.25, 40.0);
            PeriodMs += (count >= Baseline ? PeriodGain : 0.1) * (measured - PeriodMs);
        }
        return advance;
    }
}
