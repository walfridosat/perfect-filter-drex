using System.Diagnostics;
using System.Numerics;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Attributes;
using OpenTabletDriver.Plugin.Output;
using OpenTabletDriver.Plugin.Tablet;
using PerfectFilterAdaptive.Core;
using PerfectFilterAdaptive.OTD;

namespace PerfectFilterAdaptive.OTD2;

// Same estimator as "Perfect Filter Drex Ver"; what changes is WHEN the cursor is sent to Windows.
//
// v1 emits only on OTD's 1 kHz multimedia timer, so the position Windows holds is on average 0.5 ms old
// (up to 1 ms) and every tick jitters with the timer. v2 owns the output:
//   - its own thread on a high-resolution waitable timer (default 2 kHz, no busy wait),
//   - an immediate emit when a report arrives (the newest sample reaches the game within microseconds),
//   - optional MMCSS boost and CPU affinity for that thread and for OTD's report-reading thread.
// The pipeline's Emit event is re-implemented so only this thread drives the rest of the pipeline, with a
// report object of its own (OTD's report boxes are never touched from two threads).
[PluginName("Perfect Filter Drex Ver 2")]
public sealed class AdaptivePerfectFilterV2 : AsyncPositionedPipelineElement<IDeviceReport>, IPositionedPipelineElement<IDeviceReport>
{
    const float FallbackFrequencyHz = 1000f;
    const double StreamGapMs = 25.0;
    const double TeleportMinMm = 4.0;          // hover glitch minimum jump
    const double TeleportSpeedMmPerMs = 2.5;   // > 2.5 m/s implied pen speed is physically impossible
    const double UnbridgedGapMoveMm = 1.5;     // > 8 periods gap cannot be filled by SampleClock; reset if pen moved
    const double RateMismatch = 0.08;
    const int RateMismatchSamples = 350;

    static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    static double Now() => Stopwatch.GetTimestamp() * TicksToMs;

    readonly object gate = new();      // estimator + latest report
    readonly object emitLock = new();  // downstream calls are strictly serial
    AdaptiveEstimator? estimator;
    EstimatorOptions? options;
    Task<(EstimatorOptions Options, KernelBank Bank)>? build;
    bool settingsDirty = true, schedulerReady;
    double lastArrivalMs = double.NaN;
    Vector2 latestRaw; bool haveRaw;
    ITabletReport? latestReport;
    int rateMismatchRun;
    CsvLog? log;

    Action<IDeviceReport>? downstream;
    readonly OutReport outReport = new();

    Thread? outThread;
    volatile bool stopping, outputActive;
    bool readerTuned, disposed;
    readonly AutoResetEvent arrival = new(false);

    event Action<IDeviceReport> IPipelineElement<IDeviceReport>.Emit
    {
        add { lock (emitLock) downstream += value; }
        remove { lock (emitLock) downstream -= value; }
    }

    public override PipelinePosition Position => PipelinePosition.PreTransform;

    [DefaultPropertyValue(1000.0f)]
    public new float Frequency
    {
        get => base.Frequency;
        set { }
    }

    double latency = 0.0, still = 22.0, motion = 60.0, threshold = 3.8, release = 40.0, window = 100.0, outlier = 8.0;
    int order = 3;
    bool csv;
    double outputRate = 2000.0;
    bool emitOnReport = true, boost = true;
    string affinity = "";
    double holdUm = 47.0, sideUm = 30.0, fadeMmS = 6.8;
    readonly HoldZone zone = new();
    string zoneApplied = "";

    [TabletReference]
    public TabletReference? Tablet { get; set; }

    [Property("Latency"), Unit("ms"), DefaultPropertyValue(0.0), ToolTip(
        "How far behind real time the cursor is drawn.\n" +
        "0 ms: the trajectory is carried forward to the present (at most 4 samples), no added delay. Default: 0.")]
    public double LatencyMs { get => latency; set { latency = value; settingsDirty = true; } }

    [Property("Still smoothing"), Unit("Hz"), DefaultPropertyValue(22.0), ToolTip("Cutoff while still or moving steadily. Default: 22 Hz (Meta profile).")]
    public double StillCutoffHz { get => still; set { still = value; settingsDirty = true; } }

    [Property("Motion smoothing"), Unit("Hz"), DefaultPropertyValue(60.0), ToolTip("Same as v1. Default: 60 Hz.")]
    public double MotionCutoffHz { get => motion; set { motion = value; settingsDirty = true; } }

    [Property("Motion threshold"), DefaultPropertyValue(3.8), ToolTip("Disagreement z-score for full motion smoothing. Default: 3.8 (Meta profile).")]
    public double MotionThreshold { get => threshold; set { threshold = value; settingsDirty = true; } }

    [Property("Motion release"), Unit("ms"), DefaultPropertyValue(40.0), ToolTip("Same as v1. Default: 40 ms.")]
    public double ReleaseMs { get => release; set { release = value; settingsDirty = true; } }

    [Property("Window"), Unit("ms"), DefaultPropertyValue(100.0), ToolTip("Same as v1. Default: 100 ms.")]
    public double WindowMs { get => window; set { window = value; settingsDirty = true; } }

    [Property("Outlier threshold"), DefaultPropertyValue(8.0), ToolTip("Same as v1. Default: 8.")]
    public double OutlierThreshold { get => outlier; set { outlier = value; settingsDirty = true; } }

    [Property("Model order"), DefaultPropertyValue(3), ToolTip("Same as v1. Default: 3.")]
    public int Order { get => order; set { order = value; settingsDirty = true; } }

    [Property("Hold zone"), Unit("µm"), DefaultPropertyValue(47.0), ToolTip(
        "Tremor-adaptive dead zone (LFBoxZone). Scales up to this radius after landings/shaky holds and tightens to ~40%\n" +
        "when calm, releasing via raw boxcar onset detection without 1-3 px start lag. 0 = off.\n" +
        "Suggested: 47 (Meta PP profile), 48 (steadier), 45 with Still 25 (faster).")]
    public double HoldZoneUm { get => holdUm; set { holdUm = value; settingsDirty = true; } }

    [Property("Side zone"), Unit("µm"), DefaultPropertyValue(30.0), ToolTip(
        "While moving: sideways-only dead zone. Removes sideways micro-shake from the path, nothing along it\n" +
        "(no delay). 0 = off. Suggested: 30.")]
    public double SideZoneUm { get => sideUm; set { sideUm = value; settingsDirty = true; } }

    [Property("Zone fade speed"), Unit("mm/s"), DefaultPropertyValue(6.8), ToolTip(
        "Pen speed at which the hold zone is fully gone. Default: 6.8 (Meta PP profile).")]
    public double ZoneFadeSpeed { get => fadeMmS; set { fadeMmS = value; settingsDirty = true; } }

    [BooleanProperty("CSV logging", "Writes raw reports, outputs and filter state to %LOCALAPPDATA%\\OpenTabletDriver\\PerfectFilterAdaptiveLogs."),
     DefaultPropertyValue(false), ToolTip("Diagnostics only. Default: off.")]
    public bool CsvLogging { get => csv; set { csv = value; settingsDirty = true; } }

    [Property("Output rate"), Unit("Hz"), DefaultPropertyValue(2000.0), ToolTip(
        "How often the cursor is sent to Windows (own high-resolution timer, no busy wait).\n" +
        "1000 = like v1. 2000: the cursor Windows holds is on average 0.25 ms old instead of 0.5 ms. Range 250-8000.")]
    public double OutputRateHz { get => outputRate; set => outputRate = Math.Clamp(value, 250.0, 8000.0); }

    [BooleanProperty("Emit on report", "Also sends the cursor the moment a tablet report arrives."),
     DefaultPropertyValue(true), ToolTip("The newest sample reaches the game within microseconds instead of waiting for the next tick. Default: on.")]
    public bool EmitOnReport { get => emitOnReport; set => emitOnReport = value; }

    [BooleanProperty("Boost threads", "MMCSS 'Pro Audio' priority for the output thread and OTD's report reader."),
     DefaultPropertyValue(true), ToolTip("Helps when the game or OBS keeps the CPU busy. Default: on.")]
    public bool BoostThreads { get => boost; set => boost = value; }

    [Property("CPU affinity"), DefaultPropertyValue(""), ToolTip(
        "Optional hex mask of the logical CPUs for the output and reader threads, e.g. C000 = CPUs 14 and 15.\n" +
        "Empty = let Windows choose. Use it to keep the tablet away from cores that stall.")]
    public string CpuAffinity { get => affinity; set => affinity = value ?? ""; }

    EstimatorOptions BuildOptions() => new()
    {
        LatencyMs = Math.Clamp(latency, 0.0, 20.0),
        StillCutoffHz = Math.Clamp(still, 1.0, 300.0),
        MotionCutoffHz = Math.Clamp(motion, 1.0, 300.0),
        MotionThreshold = Math.Clamp(threshold, 1.0, 50.0),
        ReleaseMs = Math.Clamp(release, 0.0, 1000.0),
        WindowMs = Math.Clamp(window, 20.0, 300.0),
        OutlierThreshold = Math.Max(0.0, outlier),
        Order = Math.Clamp(order, 2, 4),
    };

    // ------------------------------------------------------------------ reader thread (OTD's)
    protected override void ConsumeState()
    {
        if (State is not ITabletReport report) return;
        double now = Now();
        EnsureScheduler();
        if (!readerTuned)
        {
            readerTuned = true;
            try { Native.Tune(boost, Native.ParseMask(affinity)); } catch { /* scheduling hints only */ }
        }
        lock (gate)
        {
            if (settingsDirty) ApplySettings();
            FinishBuild();
            Vector2 prevRaw = latestRaw;
            bool hadRaw = haveRaw;
            latestRaw = report.Position; haveRaw = true; latestReport = report;
            var est = estimator;
            if (est is null) lastArrivalMs = now;
            else
            {
                double dt = double.IsNaN(lastArrivalMs) ? double.PositiveInfinity : now - lastArrivalMs;
                bool gapReset = dt > Math.Max(StreamGapMs, 5 * est.Clock.PeriodMs);
                if (!gapReset && hadRaw && est.Count > 0)
                {
                    double cpm = CountsPerMm();
                    double dist = Vector2.Distance(report.Position, prevRaw);
                    bool unbridgedMove = dt > 8.0 * est.Clock.PeriodMs && dist > UnbridgedGapMoveMm * cpm;
                    bool impossibleJump = dist > TeleportMinMm * cpm && dist / Math.Max(0.5, dt) > TeleportSpeedMmPerMs * cpm;
                    if (unbridgedMove || impossibleJump)
                        gapReset = true;
                }
                if (gapReset)
                {
                    est.Reset();
                    zone.Reset();
                }
                lastArrivalMs = now;
                est.Push(report.Position.X, report.Position.Y, now);
                zone.PushRaw(report.Position.X, report.Position.Y);
                WatchRate(est);
                log?.Input(now, report.Position, est);
            }
        }
        EnsureOutputThread();
        if (emitOnReport && outputActive) arrival.Set();
    }

    // ------------------------------------------------------------------ OTD's 1 kHz timer: fallback only
    protected override void UpdateState()
    {
        EnsureScheduler();
        if (outputActive) return;
        EmitNow(Now());
    }

    // ------------------------------------------------------------------ own output thread
    void EnsureOutputThread()
    {
        if (outThread is not null || disposed) return;
        outThread = new Thread(OutputLoop) { IsBackground = true, Name = "Perfect Filter Drex v2 output", Priority = ThreadPriority.Highest };
        outThread.Start();
    }

    void OutputLoop()
    {
        IntPtr mm = IntPtr.Zero, timer = IntPtr.Zero;
        Native.timeBeginPeriod(1);
        try
        {
            mm = Native.Tune(boost, Native.ParseMask(affinity));
            timer = Native.CreateTimer(out bool highRes);
            if (timer == IntPtr.Zero) return;
            var handles = new[] { timer, arrival.SafeWaitHandle.DangerousGetHandle() };
            double period = 1000.0 / outputRate;
            Log.Write("Drex v2", $"output thread: {outputRate:0} Hz, high-resolution timer {(highRes ? "yes" : "NO (1 ms)")}, " +
                                 $"MMCSS {(mm != IntPtr.Zero ? "yes" : "no")}, emit on report {(emitOnReport ? "on" : "off")}");
            outputActive = true;
            double next = Now() + period;
            while (!stopping)
            {
                double now = Now();
                if (next - now < 0.05) next = now + period;   // late: drop the missed ticks, keep the grid sane
                Native.Arm(timer, next - now);
                uint r = Native.WaitForMultipleObjects(2, handles, false, 100);
                if (stopping) break;
                now = Now();
                if (r == Native.WAIT_OBJECT_0) next += period;
                if (r == Native.WAIT_OBJECT_0 || r == Native.WAIT_OBJECT_0 + 1) EmitNow(now);
                else if (r != Native.WAIT_TIMEOUT) Thread.Sleep(1);   // never spin on an error
            }
        }
        catch (Exception ex)
        {
            Log.Write("Drex v2", $"output thread stopped, falling back to OTD's timer: {ex.Message}", LogLevel.Warning);
        }
        finally
        {
            outputActive = false;
            if (timer != IntPtr.Zero) Native.CloseHandle(timer);
            Native.Untune(mm);
            Native.timeEndPeriod(1);
        }
    }

    void EmitNow(double now)
    {
        lock (emitLock)
        {
            lock (gate)
            {
                var src = latestReport;
                if (src is null || !haveRaw) return;
                var est = estimator;
                if (!PenIsInRange() && (est is null || now - lastArrivalMs > est.GapToleranceMs)) return;
                Vector2 output = latestRaw;
                if (est is not null && est.TryEvaluate(now, out double x, out double y))
                {
                    if (zone.Enabled && est.TryEvaluate(now - HoldZone.SpeedSpanMs, out double qx, out double qy))
                        zone.Apply(now, ref x, ref y, qx, qy);
                    output = new Vector2((float)x, (float)y);
                }
                else zone.Reset();
                log?.Output(now, output, est);
                outReport.CopyFrom(src, output);
            }
            try { downstream?.Invoke(outReport); }
            catch (Exception ex) { Log.Write("Drex v2", $"pipeline error: {ex.Message}", LogLevel.Warning); }
        }
    }

    // ------------------------------------------------------------------ settings / kernels (as v1)
    void EnsureScheduler()
    {
        if (schedulerReady) return;
        try { base.Frequency = FallbackFrequencyHz; schedulerReady = true; }
        catch (NullReferenceException) { /* OTD resolves the timer after construction. */ }
    }

    // Tablet counts per mm, from the digitizer spec OTD passes in (CTL-472: 15200 / 152 mm = 100).
    double CountsPerMm()
    {
        var d = Tablet?.Properties?.Specifications?.Digitizer;
        return d is not null && d.Width > 0 && d.MaxX > 0 ? d.MaxX / d.Width : 100.0;
    }

    void ApplyZone()
    {
        double cpm = CountsPerMm();
        zone.CountsPerMm = cpm;
        zone.HoldRadius = Math.Clamp(holdUm, 0.0, 500.0) * cpm / 1000.0;
        zone.SideRadius = Math.Clamp(sideUm, 0.0, 500.0) * cpm / 1000.0;
        zone.FadeSpeed = Math.Clamp(fadeMmS, 1.0, 200.0) * cpm / 1000.0;   // mm/s -> counts/ms
        string desc = zone.Enabled
            ? $"LFBox hold zone {holdUm:0.#} µm = {zone.HoldRadius:0.##} counts (calm {zone.HoldRadius * (1.9 / 4.7):0.##}), " +
              $"side zone {sideUm:0.#} µm = {zone.SideRadius:0.##} counts, fade {fadeMmS:0.#} mm/s = {zone.FadeSpeed:0.###} counts/ms ({cpm:0.#} counts/mm)"
            : "hold zone off";
        if (desc != zoneApplied) { zoneApplied = desc; Log.Write("Drex v2", desc); }
    }

    void ApplySettings()
    {
        settingsDirty = false;
        ApplyZone();
        var o = BuildOptions();
        if (csv && log is null) log = CsvLog.Start();
        else if (!csv && log is not null) { log.Dispose(); log = null; }
        if (options == o) return;
        options = o;
        double rate = estimator?.Clock is { Samples: > 600 } c ? 1000.0 / c.PeriodMs : o.NominalRateHz;
        StartBuild(o, rate);
    }

    void StartBuild(EstimatorOptions o, double rate)
    {
        if (build is not null) return;
        build = Task.Factory.StartNew(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            var bank = KernelBank.Build(o, rate);
            PrewarmJit(o, bank);
            return (o, bank);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // Pre-compiles the hot path off the real-time thread so the first stroke never stalls on JIT.
    static void PrewarmJit(EstimatorOptions o, KernelBank bank)
    {
        var dummyEst = new AdaptiveEstimator(o, bank);
        var dummyZone = new HoldZone { HoldRadius = 4.7, SideRadius = 3.0, FadeSpeed = 0.68, CountsPerMm = 100.0 };
        for (int i = 0; i < 120; i++)
        {
            double px = 10000.0 + (i & 3), py = 7000.0 + ((i >> 1) & 3);
            dummyEst.Push(px, py, i);
            dummyZone.PushRaw(px, py);
            if (dummyEst.TryEvaluate(i + 0.25, out double x, out double y) &&
                dummyEst.TryEvaluate(i + 0.25 - HoldZone.SpeedSpanMs, out double qx, out double qy))
                dummyZone.Apply(i + 0.25, ref x, ref y, qx, qy);
        }
    }

    void FinishBuild()
    {
        if (build is null || !build.IsCompleted) return;
        var done = build; build = null;
        if (!done.IsCompletedSuccessfully || options is null) return;
        var (builtFor, bank) = done.Result;
        if (builtFor != options) { StartBuild(options, bank.SampleRateHz); return; }
        if (estimator is null || estimator.Options != options) estimator = new AdaptiveEstimator(options, bank);
        else estimator.SetBank(bank);
        rateMismatchRun = 0;
    }

    void WatchRate(AdaptiveEstimator est)
    {
        if (est.Clock.Samples < 600 || options is null) return;
        double rate = 1000.0 / est.Clock.PeriodMs;
        rateMismatchRun = Math.Abs(rate / est.Bank.SampleRateHz - 1.0) > RateMismatch ? rateMismatchRun + 1 : 0;
        if (rateMismatchRun > RateMismatchSamples) { rateMismatchRun = 0; StartBuild(options, rate); }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposed)
        {
            disposed = true;
            stopping = true;
            arrival.Set();
            outThread?.Join(500);
            arrival.Dispose();
            log?.Dispose(); log = null;
        }
        base.Dispose(disposing);
    }

    // The report this element sends on. One instance, written and sent only under emitLock.
    sealed class OutReport : ITabletReport, IEraserReport, IProximityReport
    {
        public byte[] Raw { get; set; } = Array.Empty<byte>();
        public Vector2 Position { get; set; }
        public uint Pressure { get; set; }
        public bool[] PenButtons { get; set; } = Array.Empty<bool>();
        public bool Eraser { get; set; }
        public bool NearProximity { get; set; }
        public uint HoverDistance { get; set; }

        public void CopyFrom(ITabletReport src, Vector2 position)
        {
            Raw = src.Raw;
            Position = position;
            Pressure = src.Pressure;
            var b = src.PenButtons ?? Array.Empty<bool>();
            if (PenButtons.Length != b.Length) PenButtons = new bool[b.Length];
            Array.Copy(b, PenButtons, b.Length);
            Eraser = src is IEraserReport e && e.Eraser;
            if (src is IProximityReport p) { NearProximity = p.NearProximity; HoverDistance = p.HoverDistance; }
        }
    }
}
