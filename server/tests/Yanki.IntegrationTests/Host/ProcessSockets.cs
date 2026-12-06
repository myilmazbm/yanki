using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The TCP listeners and UDP sockets one process holds, read from the system's tables (<c>GetExtendedTcpTable</c> with
/// <c>TCP_TABLE_OWNER_PID_LISTENER</c>, <c>GetExtendedUdpTable</c> with <c>UDP_TABLE_OWNER_PID</c>, IPv4 and IPv6). Read
/// only; used by <see cref="LoopbackGuard.CheckProcess"/>.
/// </summary>
internal static class ProcessSockets
{
    private const int ErrorInsufficientBuffer = 122;
    private const int TcpTableOwnerPidListener = 3;
    private const int UdpTableOwnerPid = 1;

    /// <summary>One socket: protocol, local address and port.</summary>
    internal readonly record struct Socket(string Protocol, IPAddress Address, int Port)
    {
        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"{Protocol} {new IPEndPoint(Address, Port)}");
    }

    /// <summary>The sockets of <paramref name="pid"/>.</summary>
    /// <param name="pid">The process id.</param>
    public static IReadOnlyList<Socket> Of(int pid)
    {
        var sockets = new List<Socket>();
        Read(AddressFamily.InterNetwork, tcp: true, pid, sockets);
        Read(AddressFamily.InterNetworkV6, tcp: true, pid, sockets);
        Read(AddressFamily.InterNetwork, tcp: false, pid, sockets);
        Read(AddressFamily.InterNetworkV6, tcp: false, pid, sockets);
        return sockets;
    }

    private static void Read(AddressFamily family, bool tcp, int pid, List<Socket> sockets)
    {
        var v6 = family == AddressFamily.InterNetworkV6;
        int af = v6 ? 23 : 2;

        // Row layouts (iphlpapi): MIB_TCPROW_OWNER_PID 24 bytes, MIB_TCP6ROW_OWNER_PID 56, MIB_UDPROW_OWNER_PID 12,
        // MIB_UDP6ROW_OWNER_PID 28. Ports are in network order in the low two bytes of their DWORD.
        int rowSize = (tcp, v6) switch { (true, false) => 24, (true, true) => 56, (false, false) => 12, _ => 28 };
        int addressOffset = tcp && !v6 ? 4 : 0;
        int portOffset = (tcp, v6) switch { (true, false) => 8, (true, true) => 20, (false, false) => 4, _ => 20 };
        int pidOffset = (tcp, v6) switch { (true, false) => 20, (true, true) => 52, (false, false) => 8, _ => 24 };

        int size = 0;
        var buffer = IntPtr.Zero;
        try
        {
            while (true)
            {
                int result = tcp
                    ? NativeMethods.GetExtendedTcpTable(buffer, ref size, false, af, TcpTableOwnerPidListener, 0)
                    : NativeMethods.GetExtendedUdpTable(buffer, ref size, false, af, UdpTableOwnerPid, 0);
                if (result == 0 && buffer != IntPtr.Zero)
                {
                    break;
                }

                if (result != ErrorInsufficientBuffer && result != 0)
                {
                    throw new Win32Exception(result);
                }

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                buffer = Marshal.AllocHGlobal(Math.Max(size, 4));
            }

            var bytes = new byte[size];
            Marshal.Copy(buffer, bytes, 0, size);
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            for (int i = 0; i < count; i++)
            {
                var row = bytes.AsSpan(4 + (i * rowSize), rowSize);
                if (BinaryPrimitives.ReadInt32LittleEndian(row[pidOffset..]) != pid)
                {
                    continue;
                }

                var address = new IPAddress(row.Slice(addressOffset, v6 ? 16 : 4));
                int port = BinaryPrimitives.ReadUInt16BigEndian(row[portOffset..]);
                sockets.Add(new Socket(tcp ? "TCP" : "UDP", address, port));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static class NativeMethods
    {
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int af, int tableClass, int reserved);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int GetExtendedUdpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int af, int tableClass, int reserved);
    }
}
