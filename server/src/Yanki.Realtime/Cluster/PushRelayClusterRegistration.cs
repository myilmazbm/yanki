using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Core.Push;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Registration of the push relay's two ends in the cluster module (M5, T15 c, m5-push-relay): the relay's gRPC service
/// (on a <c>push-relay</c> node, around the gate the host hands in) and the inner node's client.
/// </summary>
public static class PushRelayClusterRegistration
{
    /// <summary>
    /// The inner node's relay client: <see cref="PushRelayClient"/>, and, unless <c>Yanki:Push:DirectSend</c> is true,
    /// the node's <see cref="IPushTransport"/> (with <c>TryAdd</c>; the direct sender is registered for
    /// <c>DirectSend</c> by the push module). Constructs nothing: the channel opens on the first push.
    /// </summary>
    /// <param name="services">The node's services.</param>
    /// <param name="configuration">The node's configuration (read for <c>DirectSend</c>).</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddYankiPushRelayClient(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PushRelayPeerPolicies>();
        services.TryAddSingleton<PushRelayClientUse>();
        // A factory: the certificate provider is the host's (IMeshCertificateProvider); a host without it (the realtime
        // module's own test hosts) never resolves the client, and the container's validation does not ask for it.
        services.TryAddSingleton(static sp =>
        {
            var client = new PushRelayClient(
                sp.GetRequiredService<IOptions<PushOptions>>(),
                sp.GetRequiredService<IMeshCertificateProvider>(),
                sp.GetRequiredService<PushRelayPeerPolicies>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PushRelayClient>>());
            sp.GetRequiredService<PushRelayClientUse>().MarkBuilt();
            return client;
        });
        bool directSend = configuration.GetValue<bool>($"{PushOptions.SectionName}:{nameof(PushOptions.DirectSend)}");
        if (!directSend)
        {
            services.TryAddSingleton<IPushTransport>(static sp => sp.GetRequiredService<PushRelayClient>());
        }

        return services;
    }

    /// <summary>
    /// The relay's gRPC service around <paramref name="gate"/> (the relay's gate, never the node's own
    /// <see cref="IPushTransport"/>), with its message bounds. Needs the host's <see cref="IDrainCoordinator"/>.
    /// </summary>
    /// <param name="services">The node's services.</param>
    /// <param name="gate">Resolves the relay's gate.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddYankiPushRelayService(this IServiceCollection services, Func<IServiceProvider, IPushTransport> gate)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(gate);

        services.AddGrpc().AddServiceOptions<PushRelayGrpcService>(static o =>
        {
            o.MaxReceiveMessageSize = PushRelayGrpcService.MaxMessageBytes;
            o.MaxSendMessageSize = PushRelayGrpcService.MaxMessageBytes;
        });
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PushRelayPeerPolicies>();
        services.TryAddSingleton(sp => new PushRelayGrpcService(
            gate(sp),
            sp.GetRequiredService<PushRelayPeerPolicies>(),
            sp.GetRequiredService<IDrainCoordinator>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PushRelayGrpcService>>()));
        return services;
    }

    /// <summary>
    /// Maps <c>yanki.cluster.v1.PushRelayService</c>. The host maps it on the relay's listener only (with its port gate's
    /// metadata), never on the mesh port or a client port.
    /// </summary>
    /// <param name="endpoints">The node's endpoints.</param>
    /// <returns>The endpoint's builder.</returns>
    public static IEndpointConventionBuilder MapYankiPushRelay(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapGrpcService<PushRelayGrpcService>();
    }
}

/// <summary>
/// Whether this node's container has built the relay's client (<see cref="PushRelayClient"/>). The host asks it after it
/// resolved the node's <see cref="IPushTransport"/>: a transport that is the relay's client, or that wraps it (a decorator
/// for metrics, logging or retries resolving the client while it is built), dials the relay, and the node then needs what
/// the relay knows it by. A host that put a transport of its own in place of the client never builds it.
/// </summary>
public sealed class PushRelayClientUse
{
    private int _built;

    /// <summary>The container built the relay's client.</summary>
    public bool Built => Volatile.Read(ref _built) == 1;

    internal void MarkBuilt() => Volatile.Write(ref _built, 1);
}
