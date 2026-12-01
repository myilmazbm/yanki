using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Teams;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Teams;

/// <summary>
/// Everything the team and channel handler bodies depend on, injected as one parameter so that adding a dependency
/// never changes a frozen handler signature. m3-teams owns this file. Singleton, registered by
/// <see cref="TeamEndpointsRegistration.AddYankiTeamEndpoints"/>.
/// </summary>
public sealed class TeamEndpointServices(
    IOptions<TeamsOptions> options,
    TimeProvider time,
    ILogger<TeamEndpointServices> logger,
    TeamCommands commands)
{
    /// <summary>The team limits.</summary>
    public TeamsOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the team endpoints (the reason of a 503).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The team and channel use cases.</summary>
    public TeamCommands Commands { get; } = commands ?? throw new ArgumentNullException(nameof(commands));

    /// <summary>One line per second for the 503s of all team endpoints together (<see cref="DataFailureLog"/>).</summary>
    public LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>
    /// Answers a transient backend failure: logs why (rate-limited; no token, connection string or personal data)
    /// and returns <c>503 unavailable</c>.
    /// </summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }
}
