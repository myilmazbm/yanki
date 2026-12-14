using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Core.Operations;
using Yanki.Core.Teams;
using Yanki.Core.Users;
using Yanki.Data;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.Files.Sweeping;
using Yanki.Identity;
using Yanki.Realtime;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Sessions;
using Yanki.Search;
using Yanki.Search.Hosting;
using Yanki.Server.Diagnostics.Metrics;
using Yanki.Server.Endpoints.Admin;
using Yanki.Server.Endpoints.Chat;
using Yanki.Server.Endpoints.Ops;
using Yanki.Server.Endpoints.Search;
using Yanki.Server.Endpoints.Teams;
using Yanki.Server.Endpoints.Users;
using Yanki.Server.FileMessages;
using Yanki.Server.Hosting;

namespace Yanki.Server;

/// <summary>
/// The single place where feature modules are wired into the host. Each module gets one
/// registration line in <see cref="AddModules"/> and, when it has endpoints, one mapping line in
/// <see cref="MapModules"/>. Wired: Yanki.Data, Yanki.Realtime, Yanki.Identity, (M2) the chat module (business rules in
/// Yanki.Core/Chat, HTTP endpoints in Endpoints/Chat) and (M3, m3-contracts-seams) the wave-1 modules: teams, users,
/// search (index, node, endpoint, mesh service), operations and the admin panel; (M4) the files module with its check
/// job, sweeper and file messages. Owned by the lead since wave 0 of M3.
/// </summary>
/// <remarks>
/// Role gating (docs/configuration.md "Roller"): every module registers its services on every node (an
/// unused singleton is never constructed), its hosted services start by role
/// (<c>AddHostedServiceForRole</c>), and <see cref="MapModules"/> maps client endpoints on api nodes only and
/// the mesh service on the mesh port only (<see cref="HostingPlan"/>).
/// </remarks>
public static class Modules
{
    /// <summary>
    /// Registers module services. Called after the host's own services and before the drain hosted
    /// service, so that anything a module registers here is stopped after the drain completes.
    /// </summary>
    /// <param name="builder">The application builder being configured.</param>
    public static void AddModules(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // M5 (m5-push-relay, T15 c): a node whose only role is push-relay registers the relay and nothing else (no SQL).
        if (PushRelayHosting.AddRelayOnlyNode(builder))
        {
            return;
        }

        // The process's one monotonic UUIDv7 source, before any module that makes ids.
        builder.Services.AddYankiIds();
        builder.Services.AddYankiData(builder.Configuration);
        builder.Services.AddYankiFiles(builder.Configuration);
        builder.Services.AddYankiRealtime(builder.Configuration);
        builder.Services.AddYankiRealtimeSessionCloser();

        // After Realtime: a real ISessionAuthenticator registered by Identity is the last
        // registration and wins over Realtime's fail-closed / development TryAdd. Identity also
        // registers the services behind the host's UseAuthentication, UseAuthorization and
        // UseRateLimiter (YankiHostFactory.ConfigureApplication).
        builder.Services.AddYankiIdentity(builder.Configuration);

        // M2: options shared by several modules, then the chat module and its HTTP endpoints.
        builder.Services.AddYankiChatOptions(builder.Configuration);
        builder.Services.AddYankiClusterOptions(builder.Configuration);
        builder.Services.AddYankiChat(builder.Configuration);
        builder.Services.AddYankiChatEndpoints();

        // M3 (m3-contracts-seams): one line per wave-1 module; each body is its package's. The data layer's M3 hooks
        // are called from AddYankiData. After this package only the lead edits this file.
        builder.Services.TryAddSingleton(new NodeFeatureLevel(NodeFeatureLevel.Current));
        builder.Services.AddYankiTeams(builder.Configuration);
        builder.Services.AddYankiTeamEndpoints();
        builder.Services.AddYankiUsers(builder.Configuration);
        builder.Services.AddYankiUserEndpoints();
        builder.Services.AddYankiSearchIndex(builder.Configuration);
        builder.Services.AddYankiSearchNode(builder.Configuration);
        builder.Services.AddYankiSearchEndpoints();
        builder.Services.AddYankiOperations(builder.Configuration);
        builder.Services.AddYankiOpsEndpoints();
        builder.Services.AddYankiAdminM3Endpoints();

        // M4 (m4-files-integration): the files module's wave-1 services. Their routes (uploads, downloads, previews, the
        // update routes) are the chat endpoints' and map on api nodes only (MapModules); each hosted service is gated on
        // its role and starts only when the node serves (a command that never serves builds the container, starts
        // nothing and resolves none of these): the check job (scan) and the sweeper on worker nodes, the verdict's
        // publication job on api nodes. The file messages need the files module and the realtime module above.
        builder.Services.AddYankiFileScanning();
        builder.Services.AddYankiFileSweeper(builder.Configuration);
        builder.Services.AddYankiFileMessages();

        // M5 (m5-push-relay): the relay's gate and service (served where HostingPlan.RelayListener).
        PushRelayHosting.AddRelay(builder.Services, builder.Configuration);

        // Defaults a module replaces by registering first: the loss audit is off until m3-ops registers its recorder
        // (and then until Yanki:Operations:LossAuditEnabled is true).
        builder.Services.TryAddSingleton<ILossAuditRecorder, DisabledLossAuditRecorder>();

        // Contract each module must honour:
        //   - readiness probes register health checks tagged "ready";
        //   - environment checks register IDoctorCheck singletons;
        //   - Yanki.Data registers IMigrationRunner so `yanki migrate` works;
        //   - long running work observes IDrainCoordinator.DrainToken.
    }

    /// <summary>
    /// Maps module endpoints. Called after the host's own endpoints (<c>/healthz</c>, <c>/readyz</c>,
    /// <c>/api/v1/ping</c>) have been mapped.
    /// </summary>
    /// <param name="app">The application being configured.</param>
    public static void MapModules(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var plan = app.Services.GetRequiredService<HostingPlan>();

        if (plan.ServesClients)
        {
            // WebSocket middleware must precede endpoint execution; WebApplication appends the endpoint
            // middleware after everything added here, so this is early enough.
            app.UseWebSockets();
            app.MapYankiRealtime();
            app.MapYankiIdentity();
            app.MapYankiChat();

            // M3 (m3-contracts-seams): the client routes of the wave-1 modules and the admin panel's.
            app.MapYankiTeams();
            app.MapYankiUsers();
            app.MapYankiSearch();
            app.MapYankiOps();
            app.MapYankiAdminM3();
        }

        if (plan.MeshListener)
        {
            // Served on the mesh port only: MeshListener.GatePorts refuses it on every other port, and
            // refuses everything else on the mesh port.
            app.MapYankiMesh().WithMetadata(MeshEndpointMetadata.Instance);

            // M3: the search request/response service on the same listener and allow-list (m3-search-query).
            app.MapYankiSearchService().WithMetadata(MeshEndpointMetadata.Instance);
        }

        if (plan.RelayListener)
        {
            // M5 (m5-push-relay): on the relay port only (MeshListener.GatePorts), relay-only and combined nodes alike.
            app.MapYankiPushRelay().WithMetadata(RelayEndpointMetadata.Instance);
        }
    }
}
