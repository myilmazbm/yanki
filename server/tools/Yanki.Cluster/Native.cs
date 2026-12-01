using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yanki.Cluster;

/// <summary>
/// The few Windows calls the driver needs: a console interrupt for a graceful stop, the core layout, and a kill-on-close
/// job for the tools it runs.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class Native
{
    private const uint CtrlCEvent = 0;
    private const int RelationProcessorCore = 0;

    /// <summary>
    /// Sends Ctrl+C to the console of process <paramref name="pid"/> (a node started without a window has its own
    /// hidden console): detach from our console, attach to its, ignore the event ourselves, raise it for every process
    /// of that console. Runs in a short-lived helper process (<c>yanki-cluster __interrupt</c>) because detaching
    /// would break this process's own console. The node's host stops as on Ctrl+C: drain, dump, NodeBye.
    /// </summary>
    public static bool Interrupt(int pid)
    {
        FreeConsole();
        if (!AttachConsole((uint)pid))
        {
            return false;
        }

        SetConsoleCtrlHandler(IntPtr.Zero, add: true);
        bool sent = GenerateConsoleCtrlEvent(CtrlCEvent, 0);
        Thread.Sleep(500);
        FreeConsole();
        return sent;
    }

    /// <summary>
    /// Lets this process, and so the nodes it starts, react to Ctrl+C again. A shell can start with Ctrl+C ignored (the
    /// state is inherited); a node started from it then ignores the graceful stop of <see cref="Interrupt"/> and is killed
    /// after the stop timeout without a dump. Seen on 2026-11-30 from an automation shell; harmless where Ctrl+C is on.
    /// </summary>
    public static void AllowCtrlC() => SetConsoleCtrlHandler(IntPtr.Zero, add: false);

    /// <summary>
    /// Makes this process's standard handles non-inheritable. A node outlives the command that starts it; had it
    /// inherited the command's output pipe, a shell reading that pipe would wait for the node to exit.
    /// </summary>
    public static void KeepStandardHandles()
    {
        foreach (int which in (int[])[-10, -11, -12])
        {
            IntPtr handle = GetStdHandle(which);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                SetHandleInformation(handle, HandleFlagInherit, 0);
            }
        }
    }

    private const uint HandleFlagInherit = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private static readonly Lazy<IntPtr> ToolJob = new(CreateKillOnCloseJob);

    /// <summary>
    /// Puts a tool process (<c>yanki-wsload</c>, <c>yanki-seed</c>) into this process's kill-on-close job: when the driver
    /// ends in any way, killed included, the system closes the job's handle and ends the tools with it. Nodes are not put
    /// in it: they outlive the command that starts them.
    /// </summary>
    public static void JoinToolJob(System.Diagnostics.Process process)
    {
        IntPtr job = ToolJob.Value;
        if (job == IntPtr.Zero || !AssignProcessToJobObject(job, process.Handle))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The tool could not be put in the driver's job (error {Marshal.GetLastPInvokeError()})."));
        }
    }

    private const int JobObjectBasicLimitInformation = 2;
    private const uint JobObjectLimitAffinity = 0x10;

    /// <summary>
    /// Confines a process to <paramref name="mask"/> with a job object of its own (kernel-enforced: the process cannot
    /// widen it). SQL Server LocalDB ignores <c>ALTER SERVER CONFIGURATION SET PROCESS AFFINITY</c> (accepted, no effect)
    /// and undoes a process mask set from outside within about a minute; the job holds (m3-measure, 2026-12-01). The job
    /// lives as long as the process; nothing else is changed.
    /// </summary>
    public static void ConfineToJob(System.Diagnostics.Process process, ulong mask)
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"CreateJobObject failed (error {Marshal.GetLastPInvokeError()})."));
        }

        try
        {
            // JOBOBJECT_BASIC_LIMIT_INFORMATION on x64 is 64 bytes: LimitFlags at offset 16, Affinity at offset 48.
            byte[] information = new byte[64];
            BinaryPrimitives.WriteUInt32LittleEndian(information.AsSpan(16), JobObjectLimitAffinity);
            BinaryPrimitives.WriteUInt64LittleEndian(information.AsSpan(48), mask);
            if (!SetInformationJobObject(job, JobObjectBasicLimitInformation, information, (uint)information.Length)
                || !AssignProcessToJobObject(job, process.Handle))
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The process could not be confined to {Hex(mask)} (error {Marshal.GetLastPInvokeError()})."));
            }
        }
        finally
        {
            CloseHandle(job);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    private static IntPtr CreateKillOnCloseJob()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on x64 is 144 bytes; BasicLimitInformation.LimitFlags is at offset 16.
        byte[] information = new byte[144];
        BinaryPrimitives.WriteUInt32LittleEndian(information.AsSpan(16), JobObjectLimitKillOnJobClose);
        return SetInformationJobObject(job, JobObjectExtendedLimitInformation, information, (uint)information.Length) ? job : IntPtr.Zero;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int informationClass, byte[] information, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int which);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    /// <summary>The logical-processor mask of every physical core, in core order.</summary>
    public static IReadOnlyList<ulong> PhysicalCores()
    {
        int length = 0;
        GetLogicalProcessorInformation(IntPtr.Zero, ref length);
        if (length <= 0)
        {
            return Fallback();
        }

        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetLogicalProcessorInformation(buffer, ref length))
            {
                return Fallback();
            }

            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION on x64: ULONG_PTR ProcessorMask, int Relationship, 16-byte union.
            const int entry = 32;
            byte[] bytes = new byte[length];
            Marshal.Copy(buffer, bytes, 0, length);
            var cores = new List<ulong>();
            for (int offset = 0; offset + entry <= length; offset += entry)
            {
                ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));
                int relationship = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 8));
                if (relationship == RelationProcessorCore && mask != 0)
                {
                    cores.Add(mask);
                }
            }

            return cores.Count > 0 ? [.. cores.OrderBy(BitOperations.TrailingZeroCount)] : Fallback();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static string Hex(ulong mask) => "0x" + mask.ToString("X", CultureInfo.InvariantCulture);

    public static ulong ParseHex(string text) =>
        ulong.Parse(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static List<ulong> Fallback() =>
        [.. Enumerable.Range(0, Math.Min(64, Environment.ProcessorCount)).Select(static i => 1UL << i)];

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCtrlHandler(IntPtr handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLogicalProcessorInformation(IntPtr buffer, ref int returnedLength);
}
