using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Server.Endpoints.Teams;

/// <summary>
/// Everything the team and channel handler bodies depend on, injected as one parameter so that adding a dependency
/// never changes a frozen handler signature. m3-teams owns this file: it adds constructor parameters (its use cases,
/// <c>IAuthz</c>, the buckets, <c>IChatEventSink</c>) as the bodies need them. Singleton, registered by
/// <see cref="TeamEndpointsRegistration.AddYankiTeamEndpoints"/>.
/// </summary>
public sealed class TeamEndpointServices(IOptions<TeamsOptions> options, TimeProvider time, ILogger<TeamEndpointServices> logger)
{
    /// <summary>The team limits.</summary>
    public TeamsOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the team endpoints (the reason of a 503).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}
