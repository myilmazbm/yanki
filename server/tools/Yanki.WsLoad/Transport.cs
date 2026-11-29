using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>
/// Every TCP connection of the run (WebSocket and HTTP) goes through here, so the report can say how many local
/// ports were in use and whether any connect failed because ports ran out (plan T12: such a run is invalid).
/// </summary>
/// <remarks>
/// 15k connections on one host exceed one address's default ephemeral port range, and the tool changes no system
/// setting. With <c>--source-addresses</c> each socket binds to the next loopback address with
/// <c>SO_REUSE_UNICASTPORT</c>, so Windows picks the port at connect time per 4-tuple instead of reserving it
/// across all addresses at bind time. On a host whose dynamic range is partly excluded (Hyper-V reserves blocks of
/// it) the auto-reuse pool still ends near the range's free size, whatever the number of source addresses (seen:
/// WSAENOBUFS at about 14,070 open sockets with 16 addresses). With <c>--source-ports a-b</c> the tool binds each
/// socket to an explicit port of that range on its source address instead, rotating per address and skipping a port
/// that is taken or excluded; no system setting changes.
/// </remarks>
internal sealed class Transport
{
    private const int SoReuseUnicastPort = 0x3007;

    private readonly IPAddress[] _sources;
    private readonly long[] _openPerSource;
    private readonly long[] _peakPerSource;
    private readonly Lock _endpointsGate = new();
    private readonly HashSet<IPEndPoint> _localEndpoints = [];
    private int _next;
    private long _open;
    private long _peakOpen;
    private long _connects;
    private long _connectFailures;
    private long _portExhaustion;
    private long _addressInUseRetries;
    private readonly ConcurrentDictionary<string, long> _failuresByError = new(StringComparer.Ordinal);
    private readonly List<double> _failureSeconds = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly (int From, int To)? _ports;
    private readonly int[] _nextPort;
    private long _portSkips;

    public Transport(IReadOnlyList<IPAddress> sources, (int From, int To)? ports = null)
    {
        _sources = [.. sources];
        _openPerSource = new long[Math.Max(1, _sources.Length)];
        _peakPerSource = new long[Math.Max(1, _sources.Length)];
        _ports = _sources.Length > 0 ? ports : null;
        _nextPort = new int[Math.Max(1, _sources.Length)];
    }

    /// <summary>Binds to the next free explicit port of the range on the slot's address; false when none was free in a full turn.</summary>
    private bool BindExplicit(Socket socket, int slot)
    {
        (int from, int to) = _ports!.Value;
        int size = to - from + 1;
        for (int tries = 0; tries < size; tries++)
        {
            int port = from + (int)((uint)Interlocked.Increment(ref _nextPort[slot]) % (uint)size);
            try
            {
                socket.Bind(new IPEndPoint(_sources[slot], port));
                return true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                // Taken (a socket of ours in TIME_WAIT, or another program) or excluded: the next one.
                Interlocked.Increment(ref _portSkips);
            }
        }

        return false;
    }

    public long PortExhaustionErrors => Interlocked.Read(ref _portExhaustion);

    public long ConnectFailures => Interlocked.Read(ref _connectFailures);

    /// <summary>A handler whose connections all come from this transport.</summary>
    [SuppressMessage("Security", "CA5359:Do not disable certificate validation",
        Justification = "Only when the operator passes --insecure, for on-prem deployments with a self-signed certificate.")]
    public SocketsHttpHandler CreateHandler(bool insecure, int maxConnectionsPerServer)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync,
            MaxConnectionsPerServer = maxConnectionsPerServer,
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        if (insecure)
        {
            handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = static (_, _, _, _) => true };
        }

        return handler;
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        IPAddress remote = await ResolveAsync(context.DnsEndPoint, cancellationToken);
        int slot = _sources.Length == 0 ? 0 : (int)((uint)Interlocked.Increment(ref _next) % (uint)_sources.Length);
        Socket socket;
        for (int attempt = 1; ; attempt++)
        {
            socket = new Socket(remote.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (_ports is not null)
                {
                    if (!BindExplicit(socket, slot))
                    {
                        throw new SocketException((int)SocketError.AddressNotAvailable);
                    }
                }
                else if (_sources.Length > 0)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        try
                        {
                            socket.SetSocketOption(SocketOptionLevel.Socket, (SocketOptionName)SoReuseUnicastPort, true);
                        }
                        catch (SocketException)
                        {
                            // Older Windows: the bind below reserves the port; the run may then hit exhaustion, which is counted.
                        }
                    }

                    socket.Bind(new IPEndPoint(_sources[slot], 0));
                }

                await socket.ConnectAsync(new IPEndPoint(remote, context.DnsEndPoint.Port), cancellationToken);
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 3)
            {
                // With SO_REUSE_UNICASTPORT the port is picked at connect time; once in a few thousand connects (seen
                // right after a node was killed) the pick collides with a 4-tuple still in use. A new socket picks
                // again; only a connect that still ends in the error counts as port exhaustion.
                socket.Dispose();
                Interlocked.Increment(ref _addressInUseRetries);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                Interlocked.Increment(ref _connectFailures);
                Failed(ex.SocketErrorCode.ToString());
                if (IsPortExhaustion(ex.SocketErrorCode))
                {
                    Interlocked.Increment(ref _portExhaustion);
                }

                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                Interlocked.Increment(ref _connectFailures);
                Failed(ex.GetType().Name);
                throw;
            }
        }

        Interlocked.Increment(ref _connects);
        long open = Interlocked.Increment(ref _open);
        Max(ref _peakOpen, open);
        Max(ref _peakPerSource[slot], Interlocked.Increment(ref _openPerSource[slot]));
        if (socket.LocalEndPoint is IPEndPoint local)
        {
            lock (_endpointsGate)
            {
                _localEndpoints.Add(local);
            }
        }

        return new TrackedStream(socket, this, slot);
    }

    internal static bool IsPortExhaustion(SocketError error) =>
        error is SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable
            or SocketError.NoBufferSpaceAvailable or SocketError.TooManyOpenSockets;

    private static async ValueTask<IPAddress> ResolveAsync(DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(endpoint.Host, out IPAddress? literal))
        {
            return literal;
        }

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
    }

    /// <summary>Which error ended a failed connect, and when (seconds since the generator started).</summary>
    private void Failed(string error)
    {
        _failuresByError.AddOrUpdate(error, 1, static (_, n) => n + 1);
        lock (_endpointsGate)
        {
            _failureSeconds.Add(_clock.Elapsed.TotalSeconds);
        }
    }

    private void Closed(int slot)
    {
        Interlocked.Decrement(ref _open);
        Interlocked.Decrement(ref _openPerSource[slot]);
    }

    private static void Max(ref long target, long value)
    {
        long seen = Interlocked.Read(ref target);
        while (value > seen)
        {
            long previous = Interlocked.CompareExchange(ref target, value, seen);
            if (previous == seen)
            {
                return;
            }

            seen = previous;
        }
    }

    public void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject("ports");
        json.WriteNumber("connects", Interlocked.Read(ref _connects));
        json.WriteNumber("connectFailures", ConnectFailures);
        json.WriteNumber("addressInUseRetries", Interlocked.Read(ref _addressInUseRetries));
        json.WriteString("portSelection", _ports is { } p ? string.Create(CultureInfo.InvariantCulture, $"explicit {p.From}-{p.To} per source address") : _sources.Length > 0 ? "system (SO_REUSE_UNICASTPORT)" : "system");
        json.WriteNumber("explicitPortSkips", Interlocked.Read(ref _portSkips));
        json.WriteNumber("portExhaustionErrors", PortExhaustionErrors);
        json.WriteNumber("peakOpenSockets", Interlocked.Read(ref _peakOpen));
        lock (_endpointsGate)
        {
            json.WriteNumber("distinctLocalEndpoints", _localEndpoints.Count);
            json.WriteStartArray("connectFailureSeconds");
            foreach (double at in _failureSeconds.Take(100))
            {
                json.WriteNumberValue(Math.Round(at, 1));
            }

            json.WriteEndArray();
        }

        json.WriteStartObject("connectFailuresByError");
        foreach (KeyValuePair<string, long> pair in _failuresByError.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            json.WriteNumber(pair.Key, pair.Value);
        }

        json.WriteEndObject();

        json.WriteStartArray("perSourceAddress");
        for (int i = 0; i < _sources.Length; i++)
        {
            json.WriteStartObject();
            json.WriteNumber("index", i);
            json.WriteNumber("peakOpenSockets", Interlocked.Read(ref _peakPerSource[i]));
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private sealed class TrackedStream(Socket socket, Transport owner, int slot) : NetworkStream(socket, ownsSocket: true)
    {
        private int _closed;

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                owner.Closed(slot);
            }

            base.Dispose(disposing);
        }
    }
}
