using System.Globalization;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Server.Hosting;

namespace Yanki.Server.Diagnostics;

/// <summary>
/// Runs every options validation registered with <c>ValidateOnStart</c> and the development token
/// guard that <c>yanki serve</c> applies, so that a configuration serve refuses is not reported clean.
/// The <c>Validate()</c> call surfaces sections that no check constructor reads (today
/// <c>Yanki:Realtime</c>). Invalid host sections (<c>Yanki:Node</c>, <c>Yanki:Server</c>,
/// <c>Yanki:Logging</c>) and invalid <c>Yanki:Database</c> options end doctor with exit code 3
/// before any row is printed: they fail while the host or the checks are being constructed.
/// A set fault drill (<c>Yanki:Operations:FaultDrillAfterSeconds</c>) is an error row: the node would stop itself.
/// </summary>
internal sealed class ConfigurationDoctorCheck(
    IStartupValidator startupValidator,
    IConfiguration configuration,
    IOptions<NodeOptions> node,
    IOptions<ServerOptions> server,
    IOptions<LoggingOptions> logging,
    IOptions<OperationsOptions> operations,
    IHostEnvironment environment) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "config";

    /// <inheritdoc />
    public Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            startupValidator.Validate();

            var nodeOptions = node.Value;
            var serverOptions = server.Value;
            var loggingOptions = logging.Value;

            YankiHostFactory.GuardDevTokens(configuration, serverOptions, environment);

            _ = NodeRoles.TryParse(nodeOptions.Roles, out var roles, out _);

            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["environment"] = environment.EnvironmentName,
                ["roles"] = NodeRoles.Format(roles),
                ["urls"] = string.Join(", ", serverOptions.Urls),
                ["drainSeconds"] = serverOptions.DrainSeconds.ToString(CultureInfo.InvariantCulture),
                ["certificateSource"] = serverOptions.Certificate.Source.ToString(),
                ["logDirectory"] = Logging.YankiLogging.ExpandDirectory(loggingOptions.Directory),
            };

            // The fault drill makes the node stop itself after every start: never left set by accident.
            int drill = operations.Value.FaultDrillAfterSeconds;
            if (drill > 0)
            {
                details[Metrics.FaultDrillService.Key] = drill.ToString(CultureInfo.InvariantCulture);
                return Task.FromResult(DoctorResult.Error(
                    $"The fault drill is set ({Metrics.FaultDrillService.Key}): this node stops itself with exit code 4 " +
                    $"{drill.ToString(CultureInfo.InvariantCulture)} s after every start. It is for the restart rehearsal only; remove it.",
                    details));
            }

            return Task.FromResult(DoctorResult.Ok("Configuration binds and validates.", details));
        }
        catch (YankiStartupException ex)
        {
            return Task.FromResult(DoctorResult.Error(ex.Message));
        }
        catch (InvalidOperationException ex) when (ConfigurationValueError.TryDescribe(ex, out string? line))
        {
            return Task.FromResult(DoctorResult.Error("Configuration is invalid.", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["failures"] = line,
            }));
        }
        catch (OptionsValidationException ex)
        {
            return Task.FromResult(Invalid(ex.Failures));
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(inner => inner is OptionsValidationException))
        {
            return Task.FromResult(Invalid(
                ex.Flatten().InnerExceptions.Cast<OptionsValidationException>().SelectMany(inner => inner.Failures)));
        }
    }

    private static DoctorResult Invalid(IEnumerable<string> failures) => DoctorResult.Error(
        "Configuration is invalid.",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["failures"] = string.Join(" | ", failures),
        });
}
