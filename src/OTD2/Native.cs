using System.Runtime.InteropServices;

namespace PerfectFilterAdaptive.OTD2;

// Win32 pieces for the low-latency output thread. All calls are plain user-mode scheduling APIs.
static class Native
{
    const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    const uint TIMER_ALL_ACCESS = 0x1F0003;
    public const uint WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 0x102;
    const int THREAD_PRIORITY_TIME_CRITICAL = 15;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWaitableTimerW(IntPtr attributes, bool manualReset, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr routine, IntPtr arg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetThreadPriority(IntPtr thread, int priority);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);

    [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr AvSetMmThreadCharacteristicsW(string task, out uint index);

    [DllImport("avrt.dll", SetLastError = true)]
    static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    [DllImport("winmm.dll")]
    public static extern uint timeBeginPeriod(uint ms);

    [DllImport("winmm.dll")]
    public static extern uint timeEndPeriod(uint ms);

    // High-resolution waitable timer (Windows 10 1803+): sub-millisecond expiry without a busy wait.
    public static IntPtr CreateTimer(out bool highResolution)
    {
        IntPtr h = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        highResolution = h != IntPtr.Zero;
        if (h == IntPtr.Zero) h = CreateWaitableTimerW(IntPtr.Zero, false, null);
        return h;
    }

    public static void Arm(IntPtr timer, double dueMs)
    {
        long due = -(long)Math.Max(1.0, dueMs * 10_000.0); // relative, 100 ns units
        SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
    }

    // MMCSS "Pro Audio" puts the thread in the real-time band while it is runnable; if the service refuses,
    // fall back to TIME_CRITICAL. An affinity mask of 0 leaves the thread where Windows puts it.
    public static IntPtr Tune(bool boost, ulong affinity)
    {
        IntPtr mm = IntPtr.Zero;
        if (boost)
        {
            mm = AvSetMmThreadCharacteristicsW("Pro Audio", out _);
            if (mm == IntPtr.Zero) SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
        }
        if (affinity != 0) SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)affinity);
        return mm;
    }

    public static void Untune(IntPtr mm)
    {
        if (mm != IntPtr.Zero) AvRevertMmThreadCharacteristics(mm);
    }

    public static ulong ParseMask(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        return ulong.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out ulong v) ? v : 0;
    }
}
