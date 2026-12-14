using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Serilog;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Files.Scanning;
using Yanki.Files.Sweeping;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Contracts;
using Yanki.Server.Diagnostics;
using Yanki.Server.Endpoints;
using Yanki.Server.FileMessages;
using Yanki.Server.Logging;

namespace Yanki.Server.Hosting;

/// <summary>
/// Builds the one and only Yanki host. Every command uses it: <c>serve</c> runs the resulting
/// application, while <c>migrate</c>, <c>doctor</c> and <c>config validate</c> only need the
/// service provider it produces.
/// </summary>
internal static class YankiHostFactory
{
    /// <summary>Windows service name; must match the name used by the MSI and by <c>sc.exe</c>.</summary>
    public const string WindowsServiceName = "Yanki";

    /// <summary>Seconds added on top of the drain grace period before the host is force stopped.</summary>
    public const int ShutdownTimeoutHeadroomSeconds = 15;

    /// <summary>Configuration key of the Realtime module's development token switch.</summary>
    private const string AllowDevTokensKey = "Yanki:Realtime:AllowDevTokens";

    /// <summary>Creates a fully configured builder: configuration stack, logging, options and services.</summary>
    /// <param name="arguments">Command line values that participate in configuration.</param>
    /// <returns>The builder, ready for module registration.</returns>
    public static WebApplicationBuilder CreateBuilder(HostStartupArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var isWindowsService = WindowsServiceHelpers.IsWindowsService();

        // A Windows service starts with C:\Windows\System32 as its working directory, so the
        // content root is pinned to the directory holding yanki.exe unless the command line pins
        // one itself (the ASP.NET Core test host does).
        WebApplicationBuilder builder;
        try
        {
            builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [.. arguments.HostSettings],
                ContentRootPath = arguments.HasContentRoot ? null : AppContext.BaseDirectory,
            });
        }
        catch (InvalidDataException ex)
        {
            // The default builder loads appsettings.json and appsettings.{Environment}.json from the
            // content root itself, before YankiConfigurationSources can wrap their load errors.
            Exception cause = ex;
            while (cause.InnerException is not null)
            {
                cause = cause.InnerException;
            }

            throw new YankiStartupException($"{ex.Message} {cause.Message}", ex);
        }

        YankiConfigurationSources.Apply(
            builder.Configuration,
            builder.Environment.EnvironmentName,
            builder.Environment.ContentRootPath,
            builder.Environment.ApplicationName,
            arguments);

        builder.Host.UseWindowsService(options => options.ServiceName = WindowsServiceName);

        // Roles and the mesh listener are fixed here: Kestrel's bindings are decided before the container.
        var plan = HostingPlan.From(builder.Configuration);
        builder.Services.AddSingleton(plan);

        var urls = ResolveUrls(builder.Configuration, arguments);
        if (!plan.BindsInCode)
        {
            builder.WebHost.UseUrls(urls);
        }

        AddOptions(builder, urls, plan);
        AddLogging(builder, isWindowsService);
        AddCoreServices(builder);
        ConfigureKestrel(builder);

        // M4 (m4-bind-refused): a refused bind ends the start with one line; the doctor's listen-ports check.
        ListenerBindReporting.AddServices(builder.Services, arguments);

        return builder;
    }

    /// <summary>
    /// Resolves the endpoints Kestrel binds to. <c>--urls</c> wins over configuration, and both are
    /// applied as a whole so a shorter command line list cannot leave stale entries behind.
    /// </summary>
    /// <param name="configuration">The assembled configuration.</param>
    /// <param name="arguments">Parsed command line values.</param>
    /// <returns>At least one url.</returns>
    public static string[] ResolveUrls(IConfiguration configuration, HostStartupArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(arguments);

        var fromCommandLine = arguments.Urls
            .SelectMany(value => value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();

        if (fromCommandLine.Length > 0)
        {
            return fromCommandLine;
        }

        var configured = configuration
            .GetSection($"{YankiConfiguration.ServerSection}:Urls")
            .Get<string[]>() ?? [];

        return configured.Length > 0 ? configured : [ServerOptions.DefaultUrl];
    }

    /// <summary>Binds and validates every <c>Yanki</c> section, failing fast at startup.</summary>
    private static void AddOptions(WebApplicationBuilder builder, string[] urls, HostingPlan plan)
    {
        builder.Services.AddSingleton<IValidateOptions<NodeOptions>, ValidateNodeOptions>();
        builder.Services.AddOptions<NodeOptions>()
            .Bind(builder.Configuration.GetSection(YankiConfiguration.NodeSection))
            .ValidateOnStart();

        builder.Services.AddSingleton<IValidateOptions<ServerOptions>, ValidateServerOptions>();
        builder.Services.AddOptions<ServerOptions>()
            .Bind(builder.Configuration.GetSection(YankiConfiguration.ServerSection))
            .PostConfigure(options => options.Urls = urls)
            .ValidateOnStart();

        builder.Services.AddSingleton<IValidateOptions<LoggingOptions>, ValidateLoggingOptions>();
        builder.Services.AddOptions<LoggingOptions>()
            .Bind(builder.Configuration.GetSection(YankiConfiguration.LoggingSection))
            .ValidateOnStart();

        // M2: the mesh section with the host's cross-section checks, and the SQL pool defaults.
        builder.Services.AddYankiClusterOptions(builder.Configuration);
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<ClusterOptions>, ValidateClusterHosting>());
        SqlConnectionPoolDefaults.AddServices(builder.Services, plan);
        MeshListener.AddServices(builder.Services);

        // Give the drain enough head room to finish before the host force stops.
        builder.Services.AddOptions<HostOptions>()
            .Configure<IOptions<ServerOptions>>((host, server) =>
                host.ShutdownTimeout = TimeSpan.FromSeconds(server.Value.DrainSeconds + ShutdownTimeoutHeadroomSeconds));
    }

    private static void AddLogging(WebApplicationBuilder builder, bool isWindowsService)
    {
        // Serilog is the only logging provider; UseWindowsService adds an event log provider that
        // would otherwise duplicate everything the Serilog event log sink writes.
        builder.Logging.ClearProviders();

        // The node owns its logger (M4, m4-stop-start-log): preserveStaticLogger keeps the process-wide Log.Logger out of
        // the node. Without it the library assigns the node's logger to Log.Logger, every category logger binds to
        // whatever Log.Logger is at the moment it is created, and the factory's disposal calls Log.CloseAndFlush, which
        // closes whatever Log.Logger is then. One process is one node in production, so nothing differed there; a test
        // process builds many nodes at once and their events landed in one another's folders. With it, the logger
        // factory writes to and disposes (flushing every sink) this node's logger only, and the diagnostic context binds
        // through it. The request logging middleware is pointed at the same logger in ConfigureApplication.
        var isDevelopment = builder.Environment.IsDevelopment();
        builder.Services.AddSerilog(
            (services, configuration) => YankiLogging.Configure(
                configuration,
                services.GetRequiredService<IOptions<LoggingOptions>>().Value,
                services.GetRequiredService<INodeInfo>(),
                isDevelopment,
                isWindowsService,
                services.GetService<ListenerBindRecorder>()),
            preserveStaticLogger: true);
    }

    private static void AddCoreServices(WebApplicationBuilder builder)
    {
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton(DevelopmentCertificateProbe.Store);

        builder.Services.AddSingleton<INodeInfo>(services => NodeInfo.Create(
            services.GetRequiredService<IOptions<NodeOptions>>().Value,
            services.GetRequiredService<TimeProvider>()));

        builder.Services.AddSingleton<DrainCoordinator>();
        builder.Services.AddSingleton<IDrainCoordinator>(services => services.GetRequiredService<DrainCoordinator>());

        builder.Services.AddProblemDetails();
        builder.Services.AddHealthChecks()
            .AddCheck<DrainingHealthCheck>(DrainingHealthCheck.Name, tags: ["ready"]);

        builder.Services.AddSingleton<IDoctorCheck, ConfigurationDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, CertificateDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, LogDirectoryDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, IdentityDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, OperatingSystemDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, RuntimeDoctorCheck>();

        // M2: the mesh listener and its peers, and this clock against the SQL Server clock. The latter two
        // read SQL through Yanki.Data, which Modules.AddModules registers.
        builder.Services.AddSingleton<IDoctorCheck, MeshDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, MeshPeersDoctorCheck>();
        builder.Services.AddSingleton<IDoctorCheck, ClockDoctorCheck>();

        if (builder.Environment.IsDevelopment())
        {
            // The call stays argument-free: the XML comment generator intercepts it and adds its own
            // transformer; Yanki's runs after that one (PostConfigure), on the descriptions it wrote.
            builder.Services.AddOpenApi();
            builder.Services.PostConfigure<OpenApiOptions>(YankiOpenApi.DocumentName, YankiOpenApi.Configure);
        }

        var knownProxies = builder.Configuration
            .GetSection($"{YankiConfiguration.ServerSection}:KnownProxies")
            .Get<string[]>() ?? [];

        if (knownProxies.Length == 0)
        {
            return;
        }

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders =
                ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();

            foreach (var proxy in knownProxies)
            {
                if (IPAddress.TryParse(proxy, out var address))
                {
                    options.KnownProxies.Add(address);
                }
            }
        });
    }

    private static void ConfigureKestrel(WebApplicationBuilder builder) =>
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.ConfigureEndpointDefaults(listen => listen.Protocols = HttpProtocols.Http1AndHttp2);

            // Resolved when an HTTPS endpoint is actually bound, not while the container is built:
            // `yanki doctor` has to be able to build the host on a node whose certificate is broken.
            kestrel.ConfigureHttpsDefaults(https =>
            {
                var server = kestrel.ApplicationServices.GetRequiredService<IOptions<ServerOptions>>().Value;
                var resolution = CertificateResolver.Resolve(server.Certificate);
                if (resolution.Certificate is not null)
                {
                    https.ServerCertificate = resolution.Certificate;
                }
            });

            // A mesh node binds in code (client urls and the mesh port), but not here: this callback runs when
            // Build() constructs Kestrel, for every command, before any validation. Binding loads both
            // certificates, so it happens in ConfigureApplication, after ValidateStartup (BindMeshNode).
        });

    /// <summary>
    /// Last gate before the node starts listening: refuses an unsafe transport or authentication
    /// setup and proves the certificate can be loaded and its private key used by this account, so
    /// a bad thumbprint or a missing key permission fails with one readable line instead of a node
    /// that runs but completes no TLS handshake.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <exception cref="YankiStartupException">The node must not serve with this configuration.</exception>
    public static void ValidateStartup(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var server = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value;
        GuardInsecureConfiguration(server, app.Environment);
        GuardDevTokens(app.Configuration, server, app.Environment);

        if (server.Urls.Any(url => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            var resolution = CertificateResolver.Resolve(server.Certificate);
            using var certificate = resolution.Certificate;
            if (certificate is not null)
            {
                CertificateResolver.EnsurePrivateKeyAccessible(certificate, resolution.Description);
            }

            GuardDevelopmentCertificate(app);

            if (app.Logger.IsEnabled(LogLevel.Information))
            {
                if (certificate is null)
                {
                    // DevCert: Kestrel loads the development certificate itself; the description says which.
                    app.Logger.LogInformation("Serving HTTPS with {Certificate}.", resolution.Description);
                }
                else
                {
                    app.Logger.LogInformation(
                        "Serving HTTPS with {Certificate} (thumbprint {Thumbprint}, not after {NotAfter:u}).",
                        resolution.Description,
                        certificate.Thumbprint,
                        certificate.NotAfter.ToUniversalTime());
                }
            }

            if (certificate is not null)
            {
                var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
                if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
                {
                    app.Logger.LogWarning(
                        "The server certificate {Certificate} is outside its validity period; clients will reject it.",
                        resolution.Description);
                }
            }
        }

        ValidateMesh(app);
        PushRelayHosting.Validate(app);
        ValidateComposition(app);

        var logging = app.Services.GetRequiredService<IOptions<LoggingOptions>>().Value;
        var logDirectory = YankiLogging.ExpandDirectory(logging.Directory);
        if (YankiLogging.ProbeWritable(logDirectory) is not null)
        {
            // The file sink is dropped when its directory cannot be created, and writes nothing when
            // this account cannot write there; say so in the sinks that do work. `yanki doctor`
            // (log-directory) reports the reason.
            app.Logger.LogWarning(
                "Log directory {LogDirectory} is not usable, so the file log is disabled. Run 'yanki doctor' for the reason.",
                logDirectory);
        }
    }

    /// <summary>
    /// The composition half of <see cref="ValidateStartup"/>: on a node that serves clients, resolves the seams the
    /// realtime path otherwise reaches only on a client's first frame (chat commands, delivery, the data writers and
    /// readers, the session closer) and those a file's verdict reaches only when it is published (the verdict writer
    /// and publisher, the publication job's handler), so a missing or broken registration fails here and not on the
    /// first message or the first file. On a <c>worker</c> node it resolves what the file check job and the sweeper
    /// need (their services, through them the scanner, the share and the stores, and the verdict writer). Resolving
    /// constructs singletons only: none of them reads the share, calls AMSI or opens SQL in its constructor, and the
    /// hosted services among them start later, with the host. It also refuses the module defaults that exist for
    /// hosts without the full composition: the in-memory bus on a mesh node, and the realtime module's own
    /// authenticator (fail-closed or development) in place of the sessions area's.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <exception cref="YankiStartupException">A seam is missing or is a fallback.</exception>
    internal static void ValidateComposition(WebApplication app)
    {
        var plan = app.Services.GetRequiredService<HostingPlan>();
        IServiceProvider services = app.Services;
        if ((plan.Roles & NodeRole.Worker) == NodeRole.Worker)
        {
            Type[] workerSeams =
            [
                typeof(FileCheckWorker),
                typeof(IAttachmentVerdictWriter),
                typeof(FileSweeper),
            ];
            Resolve(services, workerSeams, "The node cannot run its background jobs");
        }

        if (!plan.ServesClients)
        {
            return;
        }

        Type[] seams =
        [
            typeof(IInboundFrameHandler),
            typeof(IChatCommands),
            typeof(ConversationCommands),
            typeof(IHubDelivery),
            typeof(IChatEventSink),
            typeof(IClusterReceiver),
            typeof(IConversationMembership),
            typeof(IPresenceDirectory),
            typeof(IAuthz),
            typeof(IChatMessageWriter),
            typeof(IConversationReader),
            typeof(IConversationWriter),
            typeof(IReadCursorWriter),
            typeof(IDeliveryReader),
            typeof(ISessionConnectionCloser),
            typeof(IAttachmentVerdictWriter),
            typeof(IAttachmentVerdictPublisher),
            typeof(VerdictPublishWorker),
        ];
        Resolve(services, seams, "The node cannot serve clients");

        if (plan.MeshListener && services.GetRequiredService<IClusterBus>() is InMemoryClusterBus)
        {
            throw new YankiStartupException(
                "The node runs the mesh listener but its cluster bus is the single-node in-memory bus; " +
                "nothing it commits would reach the other nodes.");
        }

        if (services.GetRequiredService<ISessionAuthenticator>().GetType().Assembly == typeof(InMemoryClusterBus).Assembly)
        {
            throw new YankiStartupException(
                "The node's session authenticator is the realtime module's default, not the sessions area's; " +
                "no real session could connect.");
        }
    }

    private static void Resolve(IServiceProvider services, Type[] seams, string failure)
    {
        foreach (Type seam in seams)
        {
            try
            {
                _ = services.GetRequiredService(seam);
            }
            catch (InvalidOperationException ex)
            {
                throw new YankiStartupException($"{failure}: {seam.Name} does not resolve ({ex.Message}).", ex);
            }
        }
    }

    /// <summary>
    /// The mesh half of <see cref="ValidateStartup"/>: on a node that runs the mesh listener the mesh
    /// certificate must load, its private key must be usable by this account, and it must be valid now for
    /// both TLS client and server authentication (K4: the node is both on every link). Also run by
    /// <c>yanki config validate</c>, so it reports the same mesh certificate failures as serve.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <exception cref="YankiStartupException">The mesh certificate is not usable.</exception>
    internal static void ValidateMesh(WebApplication app)
    {
        var plan = app.Services.GetRequiredService<HostingPlan>();
        var cluster = app.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;
        if (!plan.MeshListener)
        {
            if (cluster.Enabled && app.Logger.IsEnabled(LogLevel.Information))
            {
                // A shared configuration file may enable the mesh for every node; api nodes join the broadcast
                // (T9) and search nodes answer search requests on the same listener (T10).
                app.Logger.LogInformation(
                    "Yanki:Cluster:Enabled is true but this node has neither the api nor the search role ({Roles}); it opens no mesh port.",
                    NodeRoles.Format(plan.Roles));
            }

            return;
        }

        var mesh = app.Services.GetRequiredService<MeshCertificate>();
        var certificate = mesh.Certificate;
        CertificateResolver.EnsurePrivateKeyAccessible(certificate, mesh.Description);

        if (!MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Client) ||
            !MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Server))
        {
            throw new YankiStartupException(
                $"The mesh certificate {mesh.Description} must allow both TLS client and server authentication " +
                "(extended key usage 1.3.6.1.5.5.7.3.2 and 1.3.6.1.5.5.7.3.1), for example from the Computer template.");
        }

        var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            throw new YankiStartupException(
                $"The mesh certificate {mesh.Description} is outside its validity period; peers would refuse it.");
        }

        if (app.Logger.IsEnabled(LogLevel.Information))
        {
            app.Logger.LogInformation(
                "Mesh listener on port {MeshPort} with {Certificate}; {Thumbprints} pinned thumbprint(s), {Subjects} allowed subject(s).",
                plan.MeshPort,
                mesh.Description,
                cluster.AllowedPeerThumbprints.Length,
                cluster.AllowedPeerSubjects.Length);
        }
    }

    /// <summary>
    /// Refuses <see cref="CertificateSource.DevCert"/> on an https url when Kestrel would find no development
    /// certificate to serve with (<see cref="DevelopmentCertificateProblem"/>). Run by serve
    /// (<see cref="ValidateStartup"/>) and by <c>yanki config validate</c>, so both refuse the same configuration.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <exception cref="YankiStartupException">Kestrel would fail to bind the https url.</exception>
    internal static void GuardDevelopmentCertificate(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var problem = DevelopmentCertificateProblem(
            app.Services.GetRequiredService<IOptions<ServerOptions>>().Value,
            app.Services.GetRequiredService<IServer>(),
            app.Services.GetRequiredService<DevelopmentCertificateProbe>(),
            app.Services.GetRequiredService<TimeProvider>());
        if (problem is not null)
        {
            throw new YankiStartupException(problem);
        }
    }

    /// <summary>
    /// The refusal of <see cref="GuardDevelopmentCertificate"/>, shared with <c>yanki doctor</c>: on DevCert with an
    /// https url, Kestrel looks for the development certificate itself and, finding none it accepts, fails while
    /// binding with an exception that names no setting.
    /// </summary>
    /// <param name="server">Validated server options.</param>
    /// <param name="listener">The host's server; only Kestrel looks for the development certificate (an in-memory
    /// test server binds nothing).</param>
    /// <param name="probe">Whether a usable development certificate exists.</param>
    /// <param name="timeProvider">The host's clock.</param>
    /// <returns>The message naming the setting, or <see langword="null"/> when the node can serve.</returns>
    internal static string? DevelopmentCertificateProblem(
        ServerOptions server,
        IServer listener,
        DevelopmentCertificateProbe probe,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (server.Certificate.Source != CertificateSource.DevCert ||
            !server.Urls.Any(url => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ||
            listener.GetType().Assembly != typeof(KestrelServerOptions).Assembly ||
            probe.HasUsableCertificate(timeProvider.GetUtcNow().UtcDateTime))
        {
            return null;
        }

        var description = CertificateResolver.Resolve(server.Certificate).Description;
        return $"{CertificateResolver.ServerSection}:Source is 'DevCert' but this account has no valid ASP.NET Core " +
            $"development certificate ({description}), so the https url cannot be served. Configure " +
            $"{CertificateResolver.ServerSection} as a Store or Pfx certificate, or serve http:// only on a lab node.";
    }

    /// <summary>
    /// Refuses the combination that silently downgrades transport security outside development.
    /// </summary>
    /// <param name="server">Validated server options.</param>
    /// <param name="environment">Host environment.</param>
    /// <exception cref="YankiStartupException">The node would run without a real certificate.</exception>
    public static void GuardInsecureConfiguration(ServerOptions server, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(environment);

        if (server.Certificate.Source != CertificateSource.DevCert ||
            environment.IsDevelopment() ||
            server.AllowInsecureHttp)
        {
            return;
        }

        throw new YankiStartupException(
            $"Yanki:Server:Certificate:Source is 'DevCert' but the environment is '{environment.EnvironmentName}'. " +
            "Configure a Store or Pfx certificate, or set Yanki:Server:AllowInsecureHttp to true for a lab node.");
    }

    /// <summary>
    /// Refuses development tokens (any caller may sign in as any user) outside development, unless
    /// the node is an explicitly insecure lab node.
    /// </summary>
    /// <param name="configuration">The assembled configuration; <c>Yanki:Realtime:AllowDevTokens</c> is read from it.</param>
    /// <param name="server">Validated server options.</param>
    /// <param name="environment">Host environment.</param>
    /// <exception cref="YankiStartupException">Dev tokens are on where they must not be.</exception>
    public static void GuardDevTokens(IConfiguration configuration, ServerOptions server, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(environment);

        var allowDevTokens = bool.TryParse(configuration[AllowDevTokensKey], out var value) && value;
        if (!allowDevTokens || environment.IsDevelopment() || server.AllowInsecureHttp)
        {
            return;
        }

        throw new YankiStartupException(
            $"{AllowDevTokensKey} is true but the environment is '{environment.EnvironmentName}'; dev tokens let " +
            "any caller sign in as any user. Turn it off, or for a lab node run with --environment Development " +
            "or set Yanki:Server:AllowInsecureHttp to true.");
    }

    /// <summary>
    /// Adds a mesh node's endpoints (client urls and the mesh port) to Kestrel's options. Kestrel reads its listen
    /// options when it starts, so they may be added after Build() constructed it; doing it here, after
    /// <see cref="ValidateStartup"/>, means a command that never serves (config validate, doctor, migrate, admin)
    /// loads no certificate for Kestrel, and serve reports a bad certificate as the setting to change.
    /// </summary>
    private static void BindMeshNode(WebApplication app, HostingPlan plan) =>
        MeshListener.Bind(app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value, plan);

    /// <summary>
    /// Applies the host's own middleware and endpoints, and on a mesh node binds its listeners; called after
    /// <see cref="ValidateStartup"/>.
    /// </summary>
    /// <param name="app">The built application.</param>
    public static void ConfigureApplication(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var server = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value;

        // First, so a request on the wrong port never reaches authentication or an endpoint.
        var plan = app.Services.GetRequiredService<HostingPlan>();
        if (plan.BindsInCode)
        {
            BindMeshNode(app, plan);
            MeshListener.GatePorts(app, plan);
        }

        if (server.KnownProxies.Length > 0)
        {
            app.UseForwardedHeaders();
        }

        app.UseExceptionHandler();
        app.UseStatusCodePages();

        if (!app.Environment.IsDevelopment())
        {
            app.UseHsts();
        }

        // The node's own logger (AddLogging): without one the middleware writes each request through Log.Logger.
        var requestLogger = app.Services.GetRequiredService<Serilog.ILogger>();
        app.UseSerilogRequestLogging(options =>
        {
            options.GetLevel = YankiRequestLogging.GetLevel;
            options.Logger = requestLogger;
        });
        WebAppHosting.Use(app);

        // Identity slots (M1). Explicit, so they run after forwarded headers (scheme and client
        // address are final) and inside request logging (401 and 429 are logged). The services
        // behind them come from Modules.AddModules (Yanki.Identity). With no default scheme, no
        // authorization metadata and no rate limit policy they pass every request through unchanged.
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        YankiEndpoints.Map(app);
    }
}
