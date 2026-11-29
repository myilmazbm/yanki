using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
/// <remarks>
/// When the inner service is a <see cref="BackgroundService"/>, the gate watches its execute task as the generic host
/// does for a directly registered one (decision S5): a fault is logged at Critical and stops the host
/// (<see cref="IHostApplicationLifetime.StopApplication"/>). A cancellation once the stop began is not a fault.
/// </remarks>
public sealed partial class RoleGatedHostedService<THostedService> : IHostedService
    where THostedService : class, IHostedService
{
    private readonly IServiceProvider _services;
    private THostedService? _inner;
    private volatile bool _stopping;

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

    /// <summary>The watch of a background service's execute task (completed when there is none).</summary>
    internal Task Watch { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_services.GetRequiredService<INodeInfo>().HasRole(Role))
        {
            return Task.CompletedTask;
        }

        _inner = _services.GetRequiredService<THostedService>();
        Task started = _inner.StartAsync(cancellationToken);
        if (_inner is not BackgroundService background)
        {
            return started;
        }

        if (started.IsCompletedSuccessfully)
        {
            StartWatch(background);
            return Task.CompletedTask;
        }

        return StartThenWatchAsync(started, background);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        return _inner?.StopAsync(cancellationToken) ?? Task.CompletedTask;
    }

    private async Task StartThenWatchAsync(Task started, BackgroundService background)
    {
        await started.ConfigureAwait(false);
        StartWatch(background);
    }

    private void StartWatch(BackgroundService background)
    {
        if (background.ExecuteTask is { } execute)
        {
            Watch = WatchAsync(execute);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Every fault of the inner service is reported and stops the host, like the generic host does.")]
    private async Task WatchAsync(Task execute)
    {
        try
        {
            await execute.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping || HostStopping())
        {
            // The stop cancelled it.
        }
        catch (Exception ex)
        {
            ILogger logger = (_services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance)
                .CreateLogger("Yanki.Core.Hosting.RoleGatedHostedService");
            LogFaulted(logger, typeof(THostedService).FullName ?? typeof(THostedService).Name, ex);
            _services.GetService<IHostApplicationLifetime>()?.StopApplication();
        }
    }

    private bool HostStopping() =>
        _services.GetService<IHostApplicationLifetime>()?.ApplicationStopping.IsCancellationRequested == true;

    [LoggerMessage(EventId = 1090, Level = LogLevel.Critical,
        Message = "The background service {Service} failed; the host stops, as for a directly registered background service.")]
    private static partial void LogFaulted(ILogger logger, string service, Exception exception);
}
