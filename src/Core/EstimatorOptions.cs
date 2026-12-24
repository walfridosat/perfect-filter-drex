namespace PerfectFilterAdaptive.Core;

// All positions are in raw tablet units and all filtering happens in uniformly
// spaced sample-index space. Times are milliseconds on one monotonic clock.
public sealed record EstimatorOptions
{
    public double NominalRateHz { get; init; } = 1000.0;
    public double WindowMs { get; init; } = 100.0;

    // Output is the trajectory estimate at (now - LatencyMs). Zero means the
    // estimate is carried forward to the current instant from the newest sample.
    public double LatencyMs { get; init; } = 0.0;

    // Whittaker-Henderson cutoff used while the pen is (statistically) still and
    // the cutoff used while it is accelerating. Kernels between them are blended.
    public double StillCutoffHz { get; init; } = 20.0;
    public double MotionCutoffHz { get; init; } = 60.0;

    // Difference order of the smoothness penalty. Polynomials below this degree
    // pass with zero bias at every latency: 2 = constant velocity, 3 = constant
    // acceleration.
    public int Order { get; init; } = 3;

    // Disagreement z-score between the still and motion estimates at which the
    // filter is fully in motion mode. The blend starts at MotionThreshold - MotionRamp.
    public double MotionThreshold { get; init; } = 5.0;
    public double MotionRamp { get; init; } = 2.0;
    public double AttackMs { get; init; } = 1.5;
    public double ReleaseMs { get; init; } = 40.0;

    // Innovation z-score above which a single report is treated as a glitch.
    // Zero disables outlier rejection. Not applied on a regular stream (see
    // DetectMissing), where a late or skipped slot looks like a jump.
    public double OutlierThreshold { get; init; } = 8.0;

    public int StrengthLevels { get; init; } = 8;

    // Per-sample upward leak of the recovered sample clock (see SampleClock).
    public double ClockLeak { get; init; } = 0.01;

    // On a regular stream (one report per USB frame, e.g. 1000 Hz with motion sync)
    // a silence of whole periods means reports were never sent; they are filled
    // with the model's prediction. A report later than MissingSlack periods past
    // its slot is first taken as following a gap, and moved back if a burst shows
    // it was only delayed.
    public bool DetectMissing { get; init; } = true;
    public double MissingSlack { get; init; } = 0.25;

    // Furthest the output may be carried ahead of the newest sample, in samples.
    // Beyond it the output holds, so a stalled stream can never run away.
    public double MaxLookaheadSamples { get; init; } = 4.0;
}
