using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Media;
using Yanki.Push;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.Server.Endpoints.Calls;

/// <summary>
/// M5 (m5-integration): the level-5 <c>Welcome</c>'s one source of truth about calls and push (<see cref="ICallWelcomeSource"/>).
/// One line in <c>Modules.AddModules</c>, after the call, media and push modules.
/// </summary>
public static class CallWelcomeRegistration
{
    /// <summary>Registers <see cref="CallWelcomeSource"/> (<c>TryAdd</c>: a test's source registered earlier wins).</summary>
    public static IServiceCollection AddYankiCallWelcome(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ICallWelcomeSource, CallWelcomeSource>();
        return services;
    }
}

/// <summary>
/// What a level-5 node may announce: <c>callsEnabled</c> only where the call module and the media module are registered
/// and <c>Yanki:Media:Nodes</c> names at least one node (calls answer 503 without one, so the buttons are not offered);
/// <c>webPushPublicKey</c> only from push's own answer (<see cref="PushAvailability"/>: on, a way out, a contact, a key),
/// never from <c>Yanki:Push:Enabled</c> alone.
/// </summary>
internal sealed class CallWelcomeSource(IServiceProvider services, IOptions<MediaOptions> media) : ICallWelcomeSource
{
    private readonly Lazy<PushAvailability?> _push = new(services.GetService<PushAvailability>);

    /// <inheritdoc />
    public bool CallsAvailable { get; } =
        services.GetService<IServiceProviderIsService>() is { } registered
        && registered.IsService(typeof(ICallStore))
        && registered.IsService(typeof(IMediaRooms))
        && media.Value.Nodes is { Length: > 0 };

    /// <inheritdoc />
    public bool WebPushOperable => _push.Value?.Operable == true;

    /// <inheritdoc />
    public ValueTask<byte[]?> GetWebPushPublicKeyAsync(CancellationToken cancellationToken) =>
        _push.Value is { } push ? push.GetAnnouncedPublicKeyAsync(cancellationToken) : ValueTask.FromResult<byte[]?>(null);
}
