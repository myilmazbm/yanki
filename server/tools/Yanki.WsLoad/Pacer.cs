using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Yanki.WsLoad;

/// <summary>
/// Waits until a monotonic deadline with sub-millisecond precision, without changing any system setting: a
/// high-resolution waitable timer (Windows 10 1803+) for the bulk of the wait, then a short spin. Task.Delay and
/// Thread.Sleep follow the 15.6 ms system tick, which would make an open-loop schedule bursty and its scheduler lag
/// meaningless. Elsewhere (or when the timer cannot be created) it sleeps in 1 ms steps and spins the last one.
/// </summary>
internal sealed class Pacer : IDisposable
{
    private static readonly long SpinTicks = Stopwatch.Frequency / 5_000; // 200 µs

    private readonly IntPtr _timer;

    public Pacer()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
        {
            _timer = NativeMethods.CreateWaitableTimerExW(
                IntPtr.Zero,
                IntPtr.Zero,
                NativeMethods.CreateWaitableTimerHighResolution,
                NativeMethods.TimerAllAccess);
        }
    }

    /// <summary>True when the high-resolution timer is in use.</summary>
    public bool HighResolution => _timer != IntPtr.Zero;

    public void WaitUntil(long deadline)
    {
        while (true)
        {
            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return;
            }

            if (remaining <= SpinTicks)
            {
                Thread.SpinWait(20);
                continue;
            }

            long sleepTicks = remaining - SpinTicks;
            if (HighResolution)
            {
                // Relative due time in 100 ns units is negative.
                long due = -Math.Max(1, sleepTicks * 10_000_000 / Stopwatch.Frequency);
                if (NativeMethods.SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    _ = NativeMethods.WaitForSingleObject(_timer, NativeMethods.Infinite);
                    continue;
                }
            }

            Thread.Sleep(sleepTicks * 1000 / Stopwatch.Frequency > 2 ? 1 : 0);
        }
    }

    public void Dispose()
    {
        if (_timer != IntPtr.Zero)
        {
            _ = NativeMethods.CloseHandle(_timer);
        }
    }
}

/// <summary>The kernel32 calls of <see cref="Pacer"/>.</summary>
internal static class NativeMethods
{
    public const uint CreateWaitableTimerHighResolution = 0x00000002;
    public const uint TimerAllAccess = 0x001F0003;
    public const uint Infinite = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWaitableTimer(
        IntPtr timer,
        ref long dueTime,
        int period,
        IntPtr completionRoutine,
        IntPtr argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);
}
