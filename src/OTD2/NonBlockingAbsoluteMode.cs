using System.Diagnostics;
using System.Numerics;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Attributes;
using OpenTabletDriver.Plugin.DependencyInjection;
using OpenTabletDriver.Plugin.Output;
using OpenTabletDriver.Plugin.Platform.Pointer;

namespace PerfectFilterAdaptive.OTD2;

// Absolute output mode whose cursor injection never blocks the pipeline.
//
// On Windows 10, SendInput returns only after DWM's "Master Input Thread" has processed the injected event, and that
// thread hit-tests against DWM's visual tree, which is locked while the compositor builds a frame. During a game with
// OBS open, 9% of the calls took 1.5-3.3 ms (raw input reached the game in ~0.025 ms regardless). With the stock
// Absolute Mode the next position can only be sent after the stuck call returns.
//
// Here OTD's own Windows pointer is cloned (same normalisation, same flags), each clone gets a worker thread, and
// Flush() only hands the newest state to a free worker. A stuck call holds one worker; the next position goes out
// through another. Pure moves are coalesced (the newest wins); button and scroll events are never dropped and keep
// their order. Workers start their calls in sequence order and at least MinSpacingMs (0.05 ms) apart. An older move can
// still overtake a newer one inside the kernel; that happened once in 90k moves and only shows a ~0.3 ms old position
// until the next move. Idle workers sleep on a kernel event (no spinning): with 0.2 ms spacing and SemaphoreSlim the
// injectors used 25.4% of a core at 3000 moves/s, now 16.4%, with the same or lower latency.
//
// Measured end to end (scratchpad OutputTest, 3000 positions/s, osu! map + OBS, raw-input sink), age of the newest
// position the game could see: stock serial p99 2.73 ms, >2 ms 7.4% of the time; 3 workers p99 2.11 ms, 1.9%;
// 16 workers p99 0.26 ms, 0.02%. A DWM stall lasts up to ~3.3 ms and each worker stuck in it covers MinSpacingMs.
[PluginName("Drex v2 Absolute Mode (sem espera do DWM)")]
public sealed class NonBlockingAbsoluteMode : AbsoluteOutputMode
{
    // Read when the injector threads start. Static, so OTD never shows or stores it; the test bench changes it.
    public static int InjectorThreads { get; set; } = 16;

    readonly ParallelPointer pointer = new();

    [Resolved]
    public IAbsolutePointer? PlatformPointer
    {
        get => pointer.Platform;
        set => pointer.Platform = value;
    }

    public override IAbsolutePointer Pointer
    {
        get => pointer;
        set { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) pointer.Dispose();
        base.Dispose(disposing);
    }
}

sealed class ParallelPointer : IAbsolutePointer, IMouseButtonHandler, IMouseScrollHandler, ISynchronousPointer, IDisposable
{
    const double MinSpacingMs = 0.05;
    static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    static double Now() => Stopwatch.GetTimestamp() * TicksToMs;

    // OTD sets this while it loads the output mode. The injector threads start here, so thread creation, JIT and the
    // MMCSS registration happen at load time and not inside the first pen stroke (that cost ~60 ms once).
    IAbsolutePointer? platform;
    public IAbsolutePointer? Platform
    {
        get => platform;
        set
        {
            platform = value;
            if (value is not null && !started) Start();
        }
    }

    enum OpKind : byte { Down, Up, ScrollV, ScrollH }
    readonly struct Op
    {
        public readonly OpKind Kind; public readonly MouseButton Button; public readonly int Amount;
        public Op(OpKind k, MouseButton b, int a) { Kind = k; Button = b; Amount = a; }
    }
    struct Job { public long Seq; public Vector2 Pos; public bool HasPos; public Op[]? Ops; }

    // Written only by OTD's pipeline thread between Flush() calls.
    Vector2 pendPos; bool pendHasPos; readonly List<Op> pendOps = new();

    readonly object gate = new();
    Job latestMove; bool haveMove;
    readonly Queue<Job> ordered = new();
    long seq, lastStarted;
    double nextSlotMs = double.NegativeInfinity;

    // Kernel event: an idle worker sleeps until it is set, without spinning first (SemaphoreSlim spins on every wait).
    readonly AutoResetEvent wake = new(false);
    Thread[]? threads;
    volatile bool stopping, started, fallback;

    public void SetPosition(Vector2 pos) { pendPos = pos; pendHasPos = true; }
    public void MouseDown(MouseButton button) => pendOps.Add(new Op(OpKind.Down, button, 0));
    public void MouseUp(MouseButton button) => pendOps.Add(new Op(OpKind.Up, button, 0));
    public void ScrollVertically(int amount) => pendOps.Add(new Op(OpKind.ScrollV, MouseButton.None, amount));
    public void ScrollHorizontally(int amount) => pendOps.Add(new Op(OpKind.ScrollH, MouseButton.None, amount));
    public void Reset() => (Platform as ISynchronousPointer)?.Reset();

    public void Flush()
    {
        if (!pendHasPos && pendOps.Count == 0) return;
        if (stopping) { pendHasPos = false; pendOps.Clear(); return; }
        if (!started) Start();
        if (fallback) { FlushSync(); return; }
        var job = new Job { Pos = pendPos, HasPos = pendHasPos, Ops = pendOps.Count > 0 ? pendOps.ToArray() : null };
        pendHasPos = false; pendOps.Clear();
        lock (gate)
        {
            job.Seq = ++seq;
            if (job.Ops is null) { latestMove = job; haveMove = true; }
            else ordered.Enqueue(job);
        }
        wake.Set();
    }

    // Stock behaviour, used only if the platform pointer cannot be cloned.
    void FlushSync()
    {
        var p = Platform;
        if (p is null) { pendHasPos = false; pendOps.Clear(); return; }
        if (pendHasPos) p.SetPosition(pendPos);
        foreach (var op in pendOps) Apply(p, op);
        pendHasPos = false; pendOps.Clear();
        (p as ISynchronousPointer)?.Flush();
    }

    void Start()
    {
        started = true;
        try
        {
            var p = platform ?? throw new InvalidOperationException("no platform pointer was resolved");
            if (p is not ISynchronousPointer) throw new InvalidOperationException($"{p.GetType().Name} is not a synchronous pointer");
            int workers = Math.Clamp(NonBlockingAbsoluteMode.InjectorThreads, 1, 64);
            threads = new Thread[workers];
            for (int i = 0; i < workers; i++)
            {
                var clone = (IAbsolutePointer)(Activator.CreateInstance(p.GetType())
                    ?? throw new InvalidOperationException("could not clone " + p.GetType().Name));
                threads[i] = new Thread(Run) { IsBackground = true, Name = $"Drex v2 injector {i + 1}", Priority = ThreadPriority.Highest };
                threads[i].Start(clone);
            }
            Log.Write("Drex v2 output", $"non-blocking absolute mode: {workers} injector threads cloning {p.GetType().Name}");
        }
        catch (Exception ex)
        {
            fallback = true;
            Log.Write("Drex v2 output", $"non-blocking mode unavailable, using the normal blocking path: {ex.Message}", LogLevel.Warning);
        }
    }

    bool TryTake(out Job job, out double slotMs)
    {
        lock (gate)
        {
            bool haveOrdered = ordered.Count > 0;
            if (haveMove && latestMove.Seq <= lastStarted) haveMove = false;   // superseded by something already sent
            if (!haveOrdered && !haveMove) { job = default; slotMs = 0; return false; }
            if (haveOrdered && (!haveMove || ordered.Peek().Seq < latestMove.Seq)) job = ordered.Dequeue();
            else { job = latestMove; haveMove = false; }
            lastStarted = job.Seq;
            if (ordered.Count > 0 || (haveMove && latestMove.Seq > lastStarted)) wake.Set();   // more queued: wake another worker
            double now = Now();
            slotMs = Math.Max(now, nextSlotMs);
            nextSlotMs = slotMs + MinSpacingMs;
            return true;
        }
    }

    void Run(object? state)
    {
        var p = (IAbsolutePointer)state!;
        var sync = (ISynchronousPointer)p;
        IntPtr mm = IntPtr.Zero;
        try { mm = Native.Tune(true, 0); } catch { /* scheduling hint only */ }
        try
        {
            while (!stopping)
            {
                if (!wake.WaitOne(200)) continue;
                while (!stopping && TryTake(out var job, out double slot))
                {
                    while (Now() < slot) Thread.SpinWait(20);
                    try
                    {
                        if (job.HasPos) p.SetPosition(job.Pos);
                        if (job.Ops is not null) foreach (var op in job.Ops) Apply(p, op);
                        sync.Flush();
                    }
                    catch (Exception ex) { Log.Write("Drex v2 output", $"injector error: {ex.Message}", LogLevel.Warning); }
                }
            }
        }
        finally
        {
            Native.Untune(mm);
            if (stopping) try { wake.Set(); } catch (ObjectDisposedException) { }   // pass the stop signal to the next worker
        }
    }

    static void Apply(IAbsolutePointer p, Op op)
    {
        switch (op.Kind)
        {
            case OpKind.Down: (p as IMouseButtonHandler)?.MouseDown(op.Button); break;
            case OpKind.Up: (p as IMouseButtonHandler)?.MouseUp(op.Button); break;
            case OpKind.ScrollV: (p as IMouseScrollHandler)?.ScrollVertically(op.Amount); break;
            case OpKind.ScrollH: (p as IMouseScrollHandler)?.ScrollHorizontally(op.Amount); break;
        }
    }

    public void Dispose()
    {
        if (stopping) return;
        stopping = true;
        if (threads is null) return;
        wake.Set();   // each worker that wakes sees stopping and passes the signal on (Run's finally)
        bool all = true;
        foreach (var t in threads) all &= t.Join(500);
        if (all) wake.Dispose();
    }
}
