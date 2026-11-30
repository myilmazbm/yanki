using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Users;

/// <summary>
/// Everything the directory handler bodies depend on (one parameter, so a new dependency never changes a frozen
/// signature): the directory, the per-user directory bucket shared by both routes (per node, like every HTTP budget),
/// the request instruments and the 503 log gate. Singleton.
/// </summary>
public sealed class UserEndpointServices
{
    private readonly TokenBucketSet<Guid> _buckets;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _rateLimited;

    /// <summary>Creates the services.</summary>
    public UserEndpointServices(
        IUserDirectory directory,
        IOptions<UserDirectoryOptions> options,
        TimeProvider time,
        IMeterFactory meterFactory,
        ILogger<UserEndpointServices> logger)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Directory = directory ?? throw new ArgumentNullException(nameof(directory));
        Options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        Time = time ?? throw new ArgumentNullException(nameof(time));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _buckets = new TokenBucketSet<Guid>(time);
        UnavailableGate = new LogRateGate(DataFailureLog.Interval, time);
        // The factory owns the meter (shared by name with the other chat instruments) and disposes it.
        Meter meter = meterFactory.Create(YankiInstruments.Meters.Chat);
        _duration = meter.CreateHistogram<double>(YankiInstruments.Chat.DirectoryDuration, "ms", "One directory request, SQL included, by type and result.");
        _rateLimited = meter.CreateCounter<long>(YankiInstruments.Chat.RateLimited, "{request}", "HTTP requests refused by a chat bucket.");
    }

    /// <summary>The organisation directory.</summary>
    public IUserDirectory Directory { get; }

    /// <summary>The directory limits.</summary>
    public UserDirectoryOptions Options { get; }

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>The log of the directory endpoints.</summary>
    public ILogger Logger { get; }

    /// <summary>One line per second for the 503s of both directory endpoints together.</summary>
    public LogRateGate UnavailableGate { get; }

    /// <summary>
    /// Takes one token of <paramref name="userId"/>'s directory bucket; false with the retry hint when it is empty (the
    /// refusal is counted).
    /// </summary>
    internal bool TryTake(Guid userId, out TimeSpan retryAfter)
    {
        if (_buckets.TryTake(userId, Options.RequestsPerSecond, Options.Burst, out retryAfter))
        {
            return true;
        }

        _rateLimited.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Budget, "directory"));
        return false;
    }

    /// <summary>Records one request (<paramref name="type"/> <c>resolve</c> or <c>search</c>; <paramref name="result"/> <c>ok</c> or a problem code).</summary>
    internal void Record(string type, string result, TimeSpan elapsed) =>
        _duration.Record(
            elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>(YankiInstruments.Tags.Type, type),
            new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));

    /// <summary>Answers a transient backend failure: logs why (rate-limited, no personal data) and returns <c>503 unavailable</c>.</summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }
}

/// <summary>Services of the directory endpoints; called once from <c>Modules.AddModules</c>. m3-users owns the body.</summary>
public static class UserEndpointsRegistration
{
    /// <summary>Registers <see cref="UserEndpointServices"/>.</summary>
    public static IServiceCollection AddYankiUserEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<UserEndpointServices>(sp));
        return services;
    }
}
