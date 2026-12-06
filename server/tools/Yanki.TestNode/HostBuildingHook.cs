using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Yanki.TestNode;

/// <summary>
/// Adds services to every host the process builds, through the hosting library's documented diagnostic event
/// (<c>Microsoft.Extensions.Hosting</c> / <c>HostBuilding</c>, the one <c>WebApplicationFactory</c> uses to reach a
/// program's host): the event hands over the builder before the service provider is made, and services added there are
/// added after the product's own registrations, so they replace them.
/// </summary>
internal sealed class HostBuildingHook : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly Action<IServiceCollection> _configure;
    private readonly List<IDisposable> _subscriptions = [];

    private HostBuildingHook(Action<IServiceCollection> configure) => _configure = configure;

    /// <summary>Starts listening; dispose to stop.</summary>
    /// <param name="configure">What to add to each host's services.</param>
    /// <returns>The hook.</returns>
    public static HostBuildingHook Install(Action<IServiceCollection> configure)
    {
        var hook = new HostBuildingHook(configure);
        hook._subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(hook));
        return hook;
    }

    /// <inheritdoc />
    public void OnNext(DiagnosticListener value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Name == "Microsoft.Extensions.Hosting")
        {
            lock (_subscriptions)
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }
    }

    /// <inheritdoc />
    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == "HostBuilding" && value.Value is IHostBuilder builder)
        {
            builder.ConfigureServices((_, services) => _configure(services));
        }
    }

    /// <inheritdoc />
    public void OnCompleted()
    {
    }

    /// <inheritdoc />
    public void OnError(Exception error)
    {
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_subscriptions)
        {
            foreach (IDisposable subscription in _subscriptions)
            {
                subscription.Dispose();
            }

            _subscriptions.Clear();
        }
    }
}
