using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Diagnostics;
using Yanki.Identity.Handoff;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>Bounds of <see cref="OidcOptions"/>; a node with values outside them does not start.</summary>
internal sealed class OidcOptionsValidation : IValidateOptions<OidcOptions>
{
    public ValidateOptionsResult Validate(string? name, OidcOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        const string Section = OidcOptions.SectionName;

        if (options.StateLifetime < TimeSpan.FromMinutes(1) || options.StateLifetime > TimeSpan.FromMinutes(30))
        {
            errors.Add($"{Section}:StateLifetime must be between 00:01:00 and 00:30:00.");
        }

        if (options.HandoffLifetime < TimeSpan.FromSeconds(5) || options.HandoffLifetime > ISignInHandoffStore.MaxLifetime)
        {
            errors.Add($"{Section}:HandoffLifetime must be between 00:00:05 and {ISignInHandoffStore.MaxLifetime:c}.");
        }

        if (options.ClockSkew < TimeSpan.Zero || options.ClockSkew > TimeSpan.FromMinutes(5))
        {
            errors.Add($"{Section}:ClockSkew must be between 00:00:00 and 00:05:00.");
        }

        if (options.MetadataRefreshInterval < TimeSpan.FromMinutes(1) || options.MinimumForcedRefreshInterval < TimeSpan.Zero ||
            options.MinimumForcedRefreshInterval > options.MetadataRefreshInterval)
        {
            errors.Add($"{Section}:MetadataRefreshInterval must be at least 00:01:00 and MinimumForcedRefreshInterval between zero and it.");
        }

        if (options.BackchannelTimeout <= TimeSpan.Zero || options.BackchannelTimeout > TimeSpan.FromMinutes(1))
        {
            errors.Add($"{Section}:BackchannelTimeout must be positive and at most 00:01:00.");
        }

        if (options.RateLimitPermits is < 1 or > 10000 ||
            options.RateLimitWindow < TimeSpan.FromSeconds(1) || options.RateLimitWindow > TimeSpan.FromHours(1))
        {
            errors.Add($"{Section}:RateLimitPermits must be between 1 and 10000 and RateLimitWindow between 00:00:01 and 01:00:00.");
        }

        if (options.HandoffPurgeInterval < TimeSpan.FromSeconds(10))
        {
            errors.Add($"{Section}:HandoffPurgeInterval must be at least 00:00:10.");
        }

        foreach (string uri in options.NativeRedirectUris ?? [])
        {
            // RFC 8252: a private-use scheme (yanki://...), a claimed https link, or loopback http. Never
            // plain http to another host, never a fragment, never a script or local scheme.
            if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) || parsed.Fragment.Length != 0 ||
                (parsed.Scheme == Uri.UriSchemeHttp && !parsed.IsLoopback) ||
                parsed.Scheme is "javascript" or "data" or "file" or "vbscript")
            {
                errors.Add($"{Section}:NativeRedirectUris must hold absolute private-use-scheme, https or loopback http URIs without a fragment.");
                break;
            }
        }

        if (!OidcEndpoints.IsLocalPath(options.BrowserReturnPath ?? string.Empty))
        {
            errors.Add($"{Section}:BrowserReturnPath must be a local path such as '/'.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>Says once at startup whether the OIDC sign-in can run on this node, and if not, why.</summary>
internal sealed class OidcStartupLog(OidcAvailability availability, ILogger<OidcAvailability> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (availability.StaticProblem is { } problem)
        {
            OidcLog.Disabled(logger, problem);
        }
        else
        {
            OidcLog.Available(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// <c>yanki doctor</c> <c>oidc</c>: Error when OIDC sources are enabled but this node cannot run the
/// sign-in, Warning when it cannot and none is enabled yet, otherwise Ok.
/// </summary>
internal sealed class OidcDoctorCheck(OidcAvailability availability, OidcSourceStore store) : IDoctorCheck
{
    public string Name => "oidc";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check must report every failure instead of throwing.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        string? problem;
        int sources;
        try
        {
            problem = await availability.GetProblemAsync(cancellationToken);
            sources = await store.CountEnabledAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return DoctorResult.Error($"The OIDC check failed: {ex.GetType().Name}.");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["enabledSources"] = sources.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (availability.RedirectUri is { } redirect)
        {
            details["redirectUri"] = redirect;
        }

        if (problem is null)
        {
            return DoctorResult.Ok("OIDC sign-in can run on this node (not verified against a real ADFS).", details);
        }

        return sources > 0 ? DoctorResult.Error(problem, details) : DoctorResult.Warning(problem, details);
    }
}

/// <summary>Deletes expired hand-over codes (<see cref="ISignInHandoffStore.PurgeExpiredAsync"/>) on a fixed interval.</summary>
internal sealed class OidcHandoffPurgeService(
    ISignInHandoffStore handoffs,
    IOptions<OidcOptions> options,
    TimeProvider timeProvider,
    ILogger<OidcHandoffPurgeService> logger) : BackgroundService
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed purge (SQL briefly unavailable) is retried at the next interval; it must not stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.HandoffPurgeInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    int deleted = await handoffs.PurgeExpiredAsync(stoppingToken);
                    OidcLog.Purged(logger, deleted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    OidcLog.PurgeFailed(logger, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host is shutting down.
        }
    }
}
