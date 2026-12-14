using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Hosting;
using Yanki.Data.Calls;
using Yanki.Data.Chat;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (m5-calls-jobs): what happens to a call when nobody sends a request. The ring deadline and the re-announcement
/// (<see cref="CallRingPass"/>), the reconciliation with the media nodes and the cards' recovery
/// (<see cref="CallReconcilePass"/>), both as chains of passes in the job queue run by <c>api</c> nodes
/// (<see cref="CallJobsWorker"/>, the pattern of M4's verdict publication: only <c>api</c> nodes join the broadcast the
/// hints need); and the call card (<see cref="CallCards"/>, the <see cref="ICallEndedObserver"/> that
/// <see cref="CallTransitions"/> calls after the commit that ends a call).
/// </summary>
/// <remarks>
/// Registered by <c>Modules.AddModules</c> after <c>AddYankiCalls()</c> and <c>AddYankiMedia()</c> (m5-integration); the flows'
/// host removes the worker (the deadline comes from the <c>ring-expire</c> action there). Needs <c>AddYankiData</c> (the job queue, the
/// connection source, the UUIDv7 source), the call module, and on api nodes the realtime module (the cards' live frame;
/// without it a card is still written and reaches clients by history and sync). Every registration is a <c>TryAdd</c>.
/// </remarks>
public static class CallJobsRegistration
{
    /// <summary>Registers the card writer and its observer, the two passes and their worker (started on api nodes only).</summary>
    public static IServiceCollection AddYankiCallJobs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<CallJobsMetrics>();
        services.TryAddSingleton<SqlCallCardWriter>();
        services.TryAddSingleton<CallCards>();
        services.TryAddSingleton<ICallEndedObserver>(static sp => sp.GetRequiredService<CallCards>());
        services.TryAddSingleton<CallRingPass>();
        services.TryAddSingleton<CallReconcilePass>();
        services.TryAddSingleton<SqlMeetingStore>();
        services.TryAddSingleton<CallMembershipBackstop>();
        services.TryAddSingleton<CallJobsGate>();
        services.AddHostedServiceForRole<CallJobsWorker>(NodeRole.Api);
        return services;
    }
}
