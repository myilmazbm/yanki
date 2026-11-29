using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yanki.Cluster;

/// <summary>The few Windows calls the driver needs: a console interrupt for a graceful stop, and the core layout.</summary>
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
