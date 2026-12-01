using Microsoft.Extensions.Configuration;
using Yanki.Core.Configuration;
using Yanki.Identity.SignIn.Ldap;
using Yanki.Server;
using Yanki.Server.Cli;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// <c>yanki config validate</c>: it prints every section the node binds, and a value the binder cannot convert is one
/// line naming the key and what it expects (the command line turns it into exit code 3, <see cref="CommandLineTests"/>).
/// </summary>
public sealed class ConfigValidateTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "validate-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort (or nothing was written).
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task Every_bound_section_is_printed_and_secrets_are_not()
    {
        var builder = YankiHostFactory.CreateBuilder(new HostStartupArguments(
            ConfigFile: null,
            Roles: "all",
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Database:ConnectionString=Server=tcp:127.0.0.1,1;Database=yanki_unused;User Id=u;Password=not-printed",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Logging:Console=false",
                "Yanki:Logging:EventLog=false",
                $"Yanki:Logging:Directory={Path.Combine(_dataDirectory, "logs")}",
                $"Yanki:Search:IndexDirectory={Path.Combine(_dataDirectory, "search")}",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        });
        Modules.AddModules(builder);
        await using var app = builder.Build();

        var bound = ConfigurationReport.BoundOptionTypes(builder.Services);
        Assert.Empty(ConfigurationReport.Unlisted(bound));

        var rows = ConfigurationReport.Rows(bound, app.Services).ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
        Assert.Equal("false", rows["Yanki:Operations:LossAuditEnabled"]);
        Assert.Equal("0", rows["Yanki:Operations:FaultDrillAfterSeconds"]);
        Assert.Equal("00:15:00", rows["Yanki:Identity:Directory:DefaultSyncInterval"]);
        Assert.Equal("DevCert", rows["Yanki:Server:Certificate:Source"]);
        Assert.Contains("password=hidden", rows["Yanki:Database:ConnectionString"], StringComparison.Ordinal);
        Assert.DoesNotContain(rows.Values, value => value.Contains("not-printed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Yanki:Operations:LossAuditEnabled", "yes", "true or false")]
    [InlineData("Yanki:Operations:MetricsRetentionDays", "twelve", "a whole number")]
    [InlineData("Yanki:Operations:ClientErrorsPerMinute", "1,5", "a number with a dot as the decimal separator, such as 2.5")]
    [InlineData("Yanki:Identity:Ldap:FailureWindow", "5m", "a duration such as 00:05:00 (hh:mm:ss) or 1.00:00:00 (d.hh:mm:ss)")]
    [InlineData("Yanki:Server:Certificate:Source", "Pem", "one of DevCert, Store, Pfx")]
    public void An_unconvertible_value_is_one_line_with_the_key_and_what_it_expects(string key, string value, string expected)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();
        string section = key[..key.LastIndexOf(':')];
        Type type = section switch
        {
            OperationsOptions.SectionName => typeof(OperationsOptions),
            "Yanki:Identity:Ldap" => typeof(LdapSignInOptions),
            _ => typeof(CertificateOptions),
        };

        var failure = Assert.ThrowsAny<InvalidOperationException>(() => configuration.GetSection(section).Get(type));

        Assert.True(ConfigurationValueError.TryDescribe(new AggregateException(failure), out string? line));
        Assert.Equal($"{key}: the value is not valid; expected {expected}.", line);
        Assert.DoesNotContain(value, line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unconvertible_values_and_validation_failures_are_all_reported_in_one_run()
    {
        var builder = YankiHostFactory.CreateBuilder(new HostStartupArguments(
            ConfigFile: null,
            Roles: "all",
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Database:ConnectionString=Server=tcp:127.0.0.1,1;Database=yanki_unused;Integrated Security=true",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Logging:Console=false",
                "Yanki:Logging:EventLog=false",
                $"Yanki:Logging:Directory={Path.Combine(_dataDirectory, "logs")}",
                $"Yanki:Search:IndexDirectory={Path.Combine(_dataDirectory, "search")}",
                "Yanki:Operations:LossAuditEnabled=yes",
                "Yanki:Identity:Ldap:FailureWindow=5m",
                "Yanki:Identity:Sessions:SlidingLifetimeDays=-5",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        });
        Modules.AddModules(builder);
        await using var app = builder.Build();

        var failures = ConfigurationReport.Failures(ConfigurationReport.BoundOptionTypes(builder.Services), app.Services);
        var lines = YankiCommandLine.InvalidConfigurationFailures(new AggregateException(failures));

        Assert.NotNull(lines);
        Assert.Contains("Yanki:Operations:LossAuditEnabled: the value is not valid; expected true or false.", lines);
        Assert.Contains(lines, line => line.StartsWith("Yanki:Identity:Ldap:FailureWindow: ", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("SlidingLifetimeDays", StringComparison.Ordinal));
        Assert.Equal(3, lines.Count);
    }
}
