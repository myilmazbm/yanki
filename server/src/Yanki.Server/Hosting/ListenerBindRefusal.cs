using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Server.Diagnostics;

namespace Yanki.Server.Hosting;

/// <summary>A bind that Windows refused: the endpoint and the socket error (10013 or 10048).</summary>
/// <param name="EndPoint">The endpoint Kestrel tried to bind.</param>
/// <param name="Error">The socket error.</param>
internal sealed record BindRefusal(EndPoint EndPoint, SocketError Error);

/// <summary>
/// Remembers every bind of Kestrel's socket transport that Windows refused with 10013 (access denied: a port Windows has
/// reserved, or one another program holds for its exclusive use) or 10048 (another program listens there), keyed by the very
/// exception object the transport threw. The start (<see cref="Cli.ServeCommand.ServeAsync"/>) turns a start failure whose
/// exception is, or wraps, one of these into one plain line; any other start failure is not found here and is reported in
/// full as before. One per node (a test process builds many).
/// </summary>
internal sealed class ListenerBindRecorder
{
    private readonly ConcurrentDictionary<Exception, BindRefusal> _refusals = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Records <paramref name="exception"/> when it is a refused bind; always returns false, so that an exception filter that
    /// calls it lets the transport's exception through unchanged (Kestrel's own handling of each family depends on its type).
    /// </summary>
    /// <param name="endPoint">The endpoint being bound.</param>
    /// <param name="exception">What the transport threw.</param>
    public bool Observe(EndPoint endPoint, Exception exception)
    {
        if (ErrorOf(exception) is { } error)
        {
            _refusals.TryAdd(exception, new BindRefusal(endPoint, error));
        }

        return false;
    }

    /// <summary>
    /// The refused bind behind <paramref name="exception"/>: the exception itself or one it wraps (Kestrel wraps 10048 in an
    /// <see cref="IOException"/>; a <c>localhost</c> url whose two loopback binds both failed in an aggregate, whose every
    /// inner exception must then be a refused bind). Null for every other failure.
    /// </summary>
    /// <param name="exception">What the start threw.</param>
    public BindRefusal? Find(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (_refusals.TryGetValue(current, out BindRefusal? refusal))
            {
                return refusal;
            }

            if (current is AggregateException aggregate)
            {
                var inner = aggregate.InnerExceptions.Select(Find).ToList();
                return inner.Count > 0 && inner.All(static found => found is not null) ? inner[0] : null;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="exception"/> is, or wraps, a recorded refused bind (the log filter's question).</summary>
    /// <param name="exception">An event's exception.</param>
    public bool IsRefusal(Exception? exception) => exception is not null && !_refusals.IsEmpty && Find(exception) is not null;

    private static SocketError? ErrorOf(Exception exception) => exception switch
    {
        AddressInUseException => SocketError.AddressAlreadyInUse,
        SocketException { SocketErrorCode: SocketError.AccessDenied or SocketError.AddressAlreadyInUse } socket => socket.SocketErrorCode,
        _ => null,
    };
}

/// <summary>The transport Kestrel binds through; a seam for tests (the product's is Kestrel's socket transport).</summary>
/// <param name="Factory">The transport factory.</param>
internal sealed record ListenerTransport(IConnectionListenerFactory Factory);

/// <summary>
/// Kestrel's socket transport with the endpoint of a refused bind remembered (<see cref="ListenerBindRecorder"/>). Only
/// <see cref="BindAsync"/> passes through here; the listener it returns is the transport's own, so accepting and serving
/// connections is untouched. Registered after Kestrel's own transport registration, so Kestrel uses it first.
/// </summary>
internal sealed class RecordingListenerFactory(IConnectionListenerFactory inner, ListenerBindRecorder recorder)
    : IConnectionListenerFactory, IConnectionListenerFactorySelector
{
    /// <inheritdoc />
    public async ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        try
        {
            return await inner.BindAsync(endpoint, cancellationToken);
        }
        catch (Exception ex) when (recorder.Observe(endpoint, ex))
        {
            // Observe returns false: the exception is never caught here.
            throw;
        }
    }

    /// <inheritdoc />
    public bool CanBind(EndPoint endpoint) => inner is not IConnectionListenerFactorySelector selector || selector.CanBind(endpoint);
}

/// <summary>Ends <c>yanki serve</c> when a listener's bind was refused; its message is the one line an administrator reads.</summary>
internal sealed class ListenerBindRefusedException : Exception
{
    public ListenerBindRefusedException()
    {
    }

    public ListenerBindRefusedException(string message)
        : base(message)
    {
    }

    public ListenerBindRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Whether the client urls came from <c>--urls</c> (for the setting a refused bind names).</summary>
/// <param name="FromCommandLine">True when <c>--urls</c> gave them.</param>
internal sealed record ClientUrlSource(bool FromCommandLine);

/// <summary>
/// M4 (m4-bind-refused): a node whose listener cannot take its port says why in one line, with event
/// <see cref="YankiLogEventIds.ListenerBindRefused"/>, instead of a stack trace in the system's language.
/// </summary>
internal static partial class ListenerBindReporting
{
    /// <summary>How long the start's failure path may spend reading the reserved ranges.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Registers the recorder, the recording transport, the range reader and the doctor's <c>listen-ports</c> check.</summary>
    /// <param name="services">The node's services.</param>
    /// <param name="arguments">The command line values (whether <c>--urls</c> gave the client urls).</param>
    public static void AddServices(IServiceCollection services, HostStartupArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);

        services.TryAddSingleton<ListenerBindRecorder>();
        services.TryAddSingleton(new ClientUrlSource(ListenPoints.UrlsFromCommandLine(arguments)));
        services.TryAddSingleton<IPortRangeReader, NetshPortRangeReader>();
        services.TryAddSingleton(static sp => new ListenerTransport(new SocketTransportFactory(
            sp.GetRequiredService<IOptions<SocketTransportOptions>>(),
            sp.GetRequiredService<ILoggerFactory>())));
        services.AddSingleton<IConnectionListenerFactory>(static sp => new RecordingListenerFactory(
            sp.GetRequiredService<ListenerTransport>().Factory,
            sp.GetRequiredService<ListenerBindRecorder>()));
        services.AddSingleton<IDoctorCheck, ListenPortsDoctorCheck>();
    }

    /// <summary>The node's listen ports, from its services.</summary>
    /// <param name="services">The node's services.</param>
    public static IReadOnlyList<ListenPoint> PointsOf(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return ListenPoints.Of(
            services.GetRequiredService<IOptions<ServerOptions>>().Value.Urls,
            services.GetService<ClientUrlSource>()?.FromCommandLine ?? false,
            services.GetRequiredService<HostingPlan>(),
            services.GetRequiredService<IOptions<ClusterOptions>>().Value,
            services.GetRequiredService<IOptions<PushOptions>>().Value);
    }

    /// <summary>
    /// When <paramref name="exception"/> from the node's start is a refused bind: writes the one line to the node's log (event
    /// <see cref="YankiLogEventIds.ListenerBindRefused"/>, Critical; as a service also the Application log) and returns the
    /// exception that ends the command with it. Null for every other failure, which the caller lets through unchanged.
    /// </summary>
    /// <param name="services">The node's services.</param>
    /// <param name="exception">What the start threw.</param>
    public static async Task<ListenerBindRefusedException?> TryReportAsync(IServiceProvider services, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(exception);

        if (services.GetService<ListenerBindRecorder>()?.Find(exception) is not { } refusal)
        {
            return null;
        }

        PortRangeReading reading = PortRangeReading.Failed("not read");
        if (refusal.Error == SocketError.AccessDenied && services.GetService<IPortRangeReader>() is { } reader)
        {
            using var timeout = new CancellationTokenSource(ReadTimeout);
            try
            {
                reading = await reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // The reader gives up with the cancellation of this path's own time limit (nothing else cancels it): the line
                // is still written, saying the ranges were not read, so a refused start never ends as a quiet cancellation.
                reading = PortRangeReading.Failed(string.Create(
                    CultureInfo.InvariantCulture,
                    $"they were not read within {ReadTimeout.TotalSeconds:0} seconds"));
            }
        }

        string line = Describe(refusal, PointsOf(services), reading);
        ILogger<ListenerBindRecorder> logger = services.GetRequiredService<ILogger<ListenerBindRecorder>>();
        LogBindRefused(logger, line);
        return new ListenerBindRefusedException(line, exception);
    }

    /// <summary>The one line for a refused bind.</summary>
    /// <param name="refusal">The refused bind.</param>
    /// <param name="points">The node's listen ports.</param>
    /// <param name="reading">Windows' port ranges (read for 10013 only).</param>
    internal static string Describe(BindRefusal refusal, IReadOnlyList<ListenPoint> points, PortRangeReading reading)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(reading);

        int portNumber = refusal.EndPoint is IPEndPoint ip ? ip.Port : 0;
        string port = portNumber.ToString(CultureInfo.InvariantCulture);
        string address = refusal.EndPoint is IPEndPoint { Address: var a } && a.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{a}]:{port}"
            : refusal.EndPoint.ToString() ?? "?";

        ListenPoint? point = points.FirstOrDefault(p => p.Mesh && p.Port == portNumber) ?? points.FirstOrDefault(p => p.Port == portNumber);
        string setting = point?.Setting ?? "a setting of this node";
        string head = $"Yanki cannot listen on {address} ({setting}) and does not start: ";

        if (refusal.Error == SocketError.AddressAlreadyInUse)
        {
            return head +
                $"another program already listens on TCP port {port} (socket error 10048, address in use). " +
                $"Find it with 'Get-NetTCPConnection -LocalPort {port} -State Listen' (OwningProcess) or 'netstat -ano -p tcp', " +
                "then stop it or give Yanki another port.";
        }

        string reserve =
            $"'netsh int ipv4 add excludedportrange protocol=tcp startport={port} numberofports=1' (and ipv6), " +
            "run while neither a program nor a reservation of Windows holds the port";
        const string List = "list them with 'netsh int ipv4 show excludedportrange protocol=tcp' (and ipv6)";
        string dynamic = reading.Dynamic.Count > 0
            ? $"the dynamic port range ({reading.DescribeDynamic()}; 'netsh int ipv4 show dynamicportrange protocol=tcp')"
            : "the dynamic port range ('netsh int ipv4 show dynamicportrange protocol=tcp')";

        string cause;
        if (reading.Problem is null && reading.ReservedBySystem(portNumber) is { } range)
        {
            cause = $"Windows has reserved TCP port {port} for its own networking (Hyper-V, containers): it lies in the excluded " +
                $"range {range} ({List}). Windows can draw these ranges anew at every restart of the machine, inside {dynamic}.";
        }
        else if (reading.Problem is null)
        {
            cause = $"TCP port {port} is not in a range Windows reserves at this moment, so another program probably holds it for its " +
                $"exclusive use ('Get-NetTCPConnection -LocalPort {port}'); a reservation of Windows that has ended since is also " +
                $"possible: Windows reserves ranges ({List}) and can draw them anew at every restart, inside {dynamic}.";
        }
        else
        {
            cause = $"Windows has reserved TCP port {port} or another program holds it for its exclusive use (the reserved ranges could " +
                $"not be read: {reading.Problem}; {List}). Windows can draw its reserved ranges anew at every restart, inside {dynamic}.";
        }

        return head + $"Windows refused the port (socket error 10013, access denied). {cause} " +
            $"Cure: give Yanki a port outside the dynamic range, or have an administrator reserve this port for Yanki with {reserve}.";
    }

    [LoggerMessage(EventId = YankiLogEventIds.ListenerBindRefused, Level = LogLevel.Critical, Message = "{Line:l}")]
    private static partial void LogBindRefused(ILogger logger, string line);
}
