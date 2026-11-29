using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Identity;
using Yanki.Realtime;
using Yanki.Realtime.Sessions;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server;

/// <summary>
/// The single place where feature modules are wired into the host. Each module gets one
/// registration line in <see cref="AddModules"/> and, when it has endpoints, one mapping line in
/// <see cref="MapModules"/>. Wired: Yanki.Data, Yanki.Realtime, Yanki.Identity and (M2) the chat module
/// (business rules in Yanki.Core/Chat, HTTP endpoints in Endpoints/Chat); the other module projects are
/// referenced but have no code yet. After wave 0 of M2 this file is m2-hosting's: role gating of the
/// lines below and the mesh listener (<c>MapYankiMesh</c> on its own endpoint) are added there.
/// </summary>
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

        // The process's one monotonic UUIDv7 source, before any module that makes ids.
        builder.Services.AddYankiIds();
        builder.Services.AddYankiData(builder.Configuration);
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

        // WebSocket middleware must precede endpoint execution; WebApplication appends the endpoint
        // middleware after everything added here, so this is early enough.
        app.UseWebSockets();
        app.MapYankiRealtime();
        app.MapYankiIdentity();
        app.MapYankiChat();
    }
}
