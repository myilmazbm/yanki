using System.Globalization;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Server.Hosting;
using Yanki.Server.Logging;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki config validate</c> — binds every <c>Yanki</c> section, reports validation failures and
/// prints the effective values of every bound section (<see cref="ConfigurationReport"/>), so an operator can see
/// exactly what the node would start with. A value the binder cannot convert ends the command with one line and exit
/// code 3 (<see cref="YankiCommandLine"/>, <see cref="ConfigurationValueError"/>).
/// </summary>
internal static class ConfigValidateCommand
{
    /// <summary>Validates configuration without starting a listener.</summary>
    /// <param name="arguments">Parsed command line values.</param>
    /// <param name="cancellationToken">Unused; kept for a uniform command signature.</param>
    /// <returns><see cref="ExitCode.InvalidConfiguration"/> when anything failed to validate.</returns>
    public static async Task<int> RunAsync(HostStartupArguments arguments, CancellationToken cancellationToken)
    {
        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);

        await using var app = builder.Build();

        // Every bound section is read first, so that all its failures (validation and unconvertible values alike) are
        // reported in one run; the startup validator alone stops at the first unconvertible value.
        var bound = ConfigurationReport.BoundOptionTypes(builder.Services);
        if (ConfigurationReport.Failures(bound, app.Services) is { Count: > 0 } failures)
        {
            throw new AggregateException(failures);
        }

        // Runs every options validation registered with ValidateOnStart (host and modules), exactly
        // as serve does before it starts listening. Failures are reported by YankiCommandLine.
        app.Services.GetRequiredService<IStartupValidator>().Validate();

        var node = app.Services.GetRequiredService<IOptions<NodeOptions>>().Value;
        var server = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value;
        var logging = app.Services.GetRequiredService<IOptions<LoggingOptions>>().Value;
        var operations = app.Services.GetRequiredService<IOptions<OperationsOptions>>().Value;

        // The server certificate and the mesh certificate are checked separately, so a node with both wrong reports
        // both in one run, the server certificate first (the order serve refuses them in).
        var exitCode = ExitCode.Success;
        Action[] guards =
        [
            () =>
            {
                YankiHostFactory.GuardInsecureConfiguration(server, app.Environment);
                YankiHostFactory.GuardDevTokens(app.Configuration, server, app.Environment);
                YankiHostFactory.GuardDevelopmentCertificate(app);
            },
            () => YankiHostFactory.ValidateMesh(app),
            () => PushRelayHosting.Validate(app),
        ];
        foreach (var guard in guards)
        {
            try
            {
                guard();
            }
            catch (YankiStartupException ex)
            {
                await Console.Error.WriteLineAsync($"Configuration is invalid: {ex.Message}");
                exitCode = ExitCode.InvalidConfiguration;
            }
        }

        _ = NodeRoles.TryParse(node.Roles, out var roles, out _);
        var plan = app.Services.GetRequiredService<HostingPlan>();

        // A relay-only node holds no push contact and no key by design: its Subject row says so instead of "(not set)".
        const string subjectKey = PushOptions.SectionName + ":" + nameof(PushOptions.Subject);
        var settings = RowsForRoles(ConfigurationReport.Rows(bound, app.Services), roles)
            .Select(row => plan.RelayOnly && row.Key == subjectKey ? (row.Key, "(not used on a relay-only node)") : row);

        // Every section the node binds (host and modules), as the node reads it; then the values derived from them.
        List<(string Key, string Value)> rows =
        [
            ("environment", app.Environment.EnvironmentName),
            ("content root", app.Environment.ContentRootPath),
            .. settings,
            ("Yanki:Web:RootPath", app.Configuration[WebAppHosting.RootPathKey] ?? $"(not set; {WebAppHosting.DefaultRootPath} next to yanki.exe)"),
            ("roles (effective)", NodeRoles.Format(roles)),
            ("push relay (effective)", PushRelayHosting.Describe(
                app.Services,
                plan,
                app.Services.GetRequiredService<IOptions<PushOptions>>().Value)),
            ("log directory (expanded)", YankiLogging.ExpandDirectory(logging.Directory)),
        ];
        if (operations.FaultDrillAfterSeconds > 0)
        {
            rows.Add(("WARNING", $"the fault drill is set: this node stops itself with exit code 4 {operations.FaultDrillAfterSeconds.ToString(CultureInfo.InvariantCulture)} s after every start; remove {Diagnostics.Metrics.FaultDrillService.Key}"));
        }

        foreach (string line in ConfigurationReport.Render(rows))
        {
            Console.WriteLine(line);
        }

        if (exitCode == ExitCode.Success)
        {
            Console.WriteLine();
            Console.WriteLine("Configuration is valid.");
        }

        return exitCode;
    }

    /// <summary>
    /// M5 (m5-integration): the sections a node binds on every role but uses on some only are shown on those roles and
    /// summed up in one line on the others: <c>Yanki:Media</c> on <c>api</c> nodes (calls, the media nodes, the signalling
    /// proxy, the call jobs), <c>Yanki:Push</c> on <c>api</c> nodes (the rule and its sender) and <c>push-relay</c> nodes
    /// (the relay's own keys). Validation is unchanged: every bound section is still validated on every node.
    /// </summary>
    internal static IEnumerable<(string Key, string Value)> RowsForRoles(IEnumerable<(string Key, string Value)> rows, NodeRole roles)
    {
        ArgumentNullException.ThrowIfNull(rows);
        bool api = (roles & NodeRole.Api) == NodeRole.Api;
        bool relay = (roles & NodeRole.PushRelay) == NodeRole.PushRelay;
        (string Section, bool Shown)[] sections =
        [
            (MediaOptions.SectionName, api),
            (PushOptions.SectionName, api || relay),
        ];
        var summarized = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string Key, string Value) row in rows)
        {
            (string Section, bool Shown)? hidden = null;
            foreach ((string section, bool shown) in sections)
            {
                if (!shown && row.Key.StartsWith(section + ":", StringComparison.Ordinal))
                {
                    hidden = (section, shown);
                    break;
                }
            }

            if (hidden is null)
            {
                yield return row;
            }
            else if (summarized.Add(hidden.Value.Section))
            {
                yield return (hidden.Value.Section, "(not used on this node's roles)");
            }
        }
    }
}
