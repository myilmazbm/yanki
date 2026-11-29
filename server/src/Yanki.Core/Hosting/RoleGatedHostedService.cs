using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Yanki.Core.Hosting;

/// <summary>
/// Role gating for background work (plan §4 m2-hosting, "rol kapılama"): a hosted service registered
/// with <see cref="AddHostedServiceForRole{THostedService}"/> is constructed and started only on a node
/// whose <see cref="INodeInfo.Roles"/> contain the required role. On any other node it is never resolved,
/// so its dependencies (SQL, mesh listener, timers) are never created either.
/// </summary>
/// <remarks>
/// <para>Every M2 hosted service uses this instead of <c>AddHostedService</c> (m2-hub-delivery: catch-up
/// timers; m2-mesh: membership heartbeat, peer manager; m2-hub-inbound: none expected). The roles in M2:
/// realtime delivery, the mesh and the chat endpoints run on <see cref="NodeRole.Api"/>; the mesh
/// additionally requires <c>Yanki:Cluster:Enabled</c>, which the mesh checks itself. Endpoint gating
/// (<c>/ws</c>, the mesh port, the HTTP API) is m2-hosting's, in <c>Yanki.Server</c>.</para>
/// <para>The gate is evaluated once, at start. <see cref="INodeInfo"/> must be registered (the host does).</para>
/// </remarks>
public static class RoleGatedHostedServiceExtensions
{
    /// <summary>
    /// Registers <typeparamref name="THostedService"/> as a singleton and as a hosted service that starts
    /// only when the node runs <paramref name="role"/> (every flag of it, for a combined value).
    /// Idempotent per service type.
    /// </summary>
    public static IServiceCollection AddHostedServiceForRole<THostedService>(this IServiceCollection services, NodeRole role)
        where THostedService : class, IHostedService
    {
        ArgumentNullException.ThrowIfNull(services);
        if (role == NodeRole.None)
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "A role-gated service needs a role.");
        }

        services.TryAddSingleton<THostedService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RoleGatedHostedService<THostedService>>(
            sp => new RoleGatedHostedService<THostedService>(sp, role)));
        return services;
    }
}

/// <summary>Starts and stops <typeparamref name="THostedService"/> only on a node that runs the role.</summary>
/// <typeparam name="THostedService">The gated service.</typeparam>
public sealed class RoleGatedHostedService<THostedService> : IHostedService
    where THostedService : class, IHostedService
{
    private readonly IServiceProvider _services;
    private THostedService? _inner;

    /// <summary>Creates the gate; the inner service is resolved only when the role is present.</summary>
    public RoleGatedHostedService(IServiceProvider services, NodeRole role)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        Role = role;
    }

    /// <summary>The role the inner service needs.</summary>
    public NodeRole Role { get; }

    /// <summary>Whether the inner service was started.</summary>
    public bool IsActive => _inner is not null;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_services.GetRequiredService<INodeInfo>().HasRole(Role))
        {
            return Task.CompletedTask;
        }

        _inner = _services.GetRequiredService<THostedService>();
        return _inner.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) =>
        _inner?.StopAsync(cancellationToken) ?? Task.CompletedTask;
}
