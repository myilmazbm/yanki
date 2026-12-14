using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Calls;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yanki.Media.Proxy;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// M5 (m5-integration): the product composes calls, meetings, media, the signalling proxy, the call jobs and push
/// (<c>Modules.AddModules</c>), and each role runs exactly its part of them: the background work and the client routes on
/// <c>api</c> nodes, nothing of it on a <c>worker</c> or a <c>search</c> node, whose doctor and <c>config validate</c> say
/// so instead of asking for the settings. A node that is only <c>push-relay</c> registers the relay and nothing else
/// (<c>PushRelayNodeTests.A_relay_only_node_starts_without_a_connection_string_and_opens_no_SQL_connection</c>).
/// </summary>
public sealed class M5ModuleRoleTests : IDisposable
{
    /// <summary>The M5 background services and the role each runs on (docs/configuration.md "Roller").</summary>
    private static readonly string[] ApiServices =
    [
        "CallJobsWorker",          // the ring pass and the reconciliation chains (T4)
        "CallLinkRepairService",   // the hints' repair when a mesh link returns (T1 d)
        "CallMembershipService",   // P19/P36: leaving the conversation leaves the call
        "MediaNodeProber",         // the media nodes' health (T6)
        "MediaWebhookDispatcher",  // the webhook's events (T4)
        "PushRuleWorker",          // the push rule (T15 a)
    ];

    /// <summary>A media node is configured on every node: only the role decides what runs.</summary>
    private static readonly string[] MediaSettings =
    [
        "Yanki:Server:PublicUrl=http://127.0.0.1:1",
        "Yanki:Media:Nodes:0:Name=media-1",
        "Yanki:Media:Nodes:0:Url=http://127.0.0.1:1",
    ];

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "m5-roles-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_dataDirectory);

    [Theory]
    [InlineData("api")]
    [InlineData("worker")]
    [InlineData("search")]
    [InlineData("all")]
    public async Task Each_role_runs_and_maps_exactly_its_part_of_M5(string roles)
    {
        bool api = roles is "api" or "all";
        await using WebApplication app = RoleHost.Build(roles, _dataDirectory, MediaSettings);

        // The modules are composed on every node (an unused singleton is never built).
        Assert.NotNull(app.Services.GetService<ICallStore>());
        Assert.NotNull(app.Services.GetService<IMediaRooms>());
        Assert.NotNull(app.Services.GetService<MediaSignalProxy>());
        Assert.NotNull(app.Services.GetService<ICallWelcomeSource>());

        // The client routes and the proxy only where clients are served.
        List<string> patterns = [.. ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(static endpoint => endpoint.RoutePattern.RawText ?? string.Empty)];
        Assert.Equal(api, patterns.Contains(MediaSignalPaths.RoutePattern));
        Assert.Equal(api, patterns.Any(static p => p.StartsWith("/internal/livekit/webhook", StringComparison.Ordinal)));
        Assert.Equal(api, patterns.Any(static p => p.StartsWith("/api/v1/calls", StringComparison.Ordinal)));
        Assert.Equal(api, patterns.Any(static p => p.StartsWith("/api/v1/push", StringComparison.Ordinal)));

        // Started (the database refuses at once: the jobs only log their failed polls), the gates decide what runs.
        await app.StartAsync();
        try
        {
            List<string> active = [.. app.Services.GetServices<IHostedService>()
                .Where(static s => s.GetType() is { IsGenericType: true } t && t.GetGenericTypeDefinition() == typeof(RoleGatedHostedService<>))
                .Where(static s => (bool)s.GetType().GetProperty(nameof(RoleGatedHostedService<IHostedService>.IsActive))!.GetValue(s)!)
                .Select(static s => s.GetType().GetGenericArguments()[0].Name)
                .Where(static name => ApiServices.Contains(name))
                .Order(StringComparer.Ordinal)];
            Assert.Equal(api ? ApiServices : [], active);
        }
        finally
        {
            await app.StopAsync();
        }

        // Off the api role, the M5 doctor lines say the node does not use them, whatever the settings hold.
        if (!api)
        {
            IReadOnlyList<DoctorCheckOutcome> rows = await DoctorRunner.RunAsync(
                app.Services.GetServices<IDoctorCheck>().Where(static c => c.Name is "media-nodes" or "push"),
                TimeProvider.System,
                CancellationToken.None);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, static r =>
            {
                Assert.Equal(DoctorSeverity.Ok, r.Result.Severity);
                Assert.StartsWith("Not an api node", r.Result.Message, StringComparison.Ordinal);
            });
        }
    }

    [Theory]
    [InlineData(false, null, false, false)]
    [InlineData(true, null, true, false)]
    [InlineData(true, "mailto:push-admin@corp.example", false, true)]
    [InlineData(true, "mailto:push-admin@corp.example", true, true)]
    public async Task The_welcome_announces_calls_with_a_media_node_and_the_key_only_where_push_is_operable(
        bool pushOn, string? subject, bool mediaNode, bool keyAnnounced)
    {
        // Push on with a way out (a transport in place of the relay's client) and a key: the contact decides (P23). The
        // announcement is the product's (CallAnnouncement over the composed node), read as a level-5 Welcome would.
        List<string> settings = pushOn
            ? ["Yanki:Push:Enabled=true", "Yanki:Push:AllowedHosts:0=push.example.net", "Yanki:Push:Relay:Url=https://relay.corp.example:9445", "Yanki:Push:Relay:AllowedThumbprints:0=" + new string('A', 40)]
            : [];
        if (subject is not null)
        {
            settings.Add("Yanki:Push:Subject=" + subject);
        }

        if (mediaNode)
        {
            settings.AddRange(MediaSettings);
        }

        await using WebApplication app = RoleHost.Build(
            "api",
            _dataDirectory,
            services: null,
            servicesAfterModules: static services =>
            {
                services.RemoveAll<Yanki.Core.Push.IWebPushKeyStore>();
                services.AddSingleton<Yanki.Core.Push.IWebPushKeyStore>(new Yanki.Push.Sender.FakeWebPushKeyStore());
                services.AddSingleton<Yanki.Core.Push.IPushTransport>(new Yanki.Push.Sender.FakePushService());
            },
            [.. settings]);

        var announcement = new CallAnnouncement(app.Services, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        CallWelcome welcome = await announcement.GetAsync(CancellationToken.None);

        Assert.Equal(mediaNode, welcome.CallsEnabled);
        Assert.Equal(keyAnnounced, welcome.WebPushPublicKey is { Length: > 0 });
    }

    [Theory]
    [InlineData(NodeRole.Api, true, true)]
    [InlineData(NodeRole.Worker, false, false)]
    [InlineData(NodeRole.Search, false, false)]
    [InlineData(NodeRole.PushRelay, false, true)]
    public void Config_validate_shows_the_M5_sections_on_the_roles_that_use_them(NodeRole roles, bool media, bool push)
    {
        (string Key, string Value)[] rows =
        [
            ("Yanki:Chat:MaxBodyLength", "4000"),
            ("Yanki:Media:RingSeconds", "30"),
            ("Yanki:Media:Nodes", "(empty)"),
            ("Yanki:Push:Enabled", "False"),
            ("Yanki:Push:Subject", "(not set)"),
        ];

        List<(string Key, string Value)> shown = [.. ConfigValidateCommand.RowsForRoles(rows, roles)];

        Assert.Contains(("Yanki:Chat:MaxBodyLength", "4000"), shown);
        Assert.Equal(media, shown.Contains(("Yanki:Media:RingSeconds", "30")));
        Assert.Equal(!media, shown.Contains(("Yanki:Media", "(not used on this node's roles)")));
        Assert.Equal(push, shown.Contains(("Yanki:Push:Enabled", "False")));
        Assert.Equal(!push, shown.Contains(("Yanki:Push", "(not used on this node's roles)")));
    }
}
