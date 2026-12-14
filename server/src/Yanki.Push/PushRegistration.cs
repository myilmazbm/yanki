using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Push.Keys;
using Yanki.Push.Notification;
using Yanki.Push.Rule;
using Yanki.Push.Sender;

namespace Yanki.Push;

/// <summary>M5 (m5-push-core): the one registration of push on an inner node.</summary>
public static class PushRegistration
{
    /// <summary>
    /// Registers the rule (its job, started on <c>api</c> nodes only and only when push is on), the sender, the direct
    /// sender (resolved only behind <c>Yanki:Push:DirectSend</c>), the availability the announcement reads, the
    /// notification read, the key administration and the doctor's <c>push</c> line. Registers no
    /// <see cref="Core.Push.IPushTransport"/>: the relay's client is m5-push-relay's, the fake a test's. Needs
    /// <c>AddYankiData</c> (the stores, the job queue, the options), an <see cref="IPushPresence"/> on <c>api</c> nodes (the
    /// binary registers it over the realtime module) and the host's <see cref="TimeProvider"/> and <see cref="INodeInfo"/>.
    /// Idempotent.
    /// </summary>
    public static IServiceCollection AddYankiPush(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PushMetrics>();
        services.TryAddSingleton<PushTransportResolver>();
        services.TryAddSingleton<PushAvailability>();
        services.TryAddSingleton<DirectPushTransport>();
        services.TryAddSingleton<PushSender>();
        services.TryAddSingleton<IPushRuleSource, SqlPushRuleSource>();
        services.TryAddSingleton<IPushQueue>(static sp => sp.GetRequiredService<PushSender>());
        services.TryAddSingleton<PushRuleEngine>();
        services.TryAddSingleton<PushNotificationReader>();
        services.TryAddSingleton<SessionDeviceReader>();
        services.TryAddSingleton<WebPushKeyAdministration>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, PushDoctorCheck>());
        services.AddHostedServiceForRole<PushRuleWorker>(NodeRole.Api);
        return services;
    }
}
