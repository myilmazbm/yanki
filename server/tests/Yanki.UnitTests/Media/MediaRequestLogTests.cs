using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Hosting;
using Yanki.Server.Logging;

namespace Yanki.UnitTests.Media;

/// <summary>
/// m5-media-proxy: the request log's rule for the signalling proxy. A dead media node makes every client retry about once
/// a second, each answered 502 (or 504): those request lines are Warning and stay in the node's own log (the proxy writes
/// one rate-gated line of its own); a 502 anywhere else is still Error and still reaches the Application log. No line of
/// YARP's is written whatever its level.
/// </summary>
public sealed class MediaRequestLogTests
{
    [Fact]
    public async Task A_failed_media_node_is_a_warning_of_the_nodes_own_log_and_yarp_writes_nothing()
    {
        var nodeLog = new KeepSink();
        var applicationLog = new KeepSink();
        LoggerConfiguration configuration = new LoggerConfiguration().MinimumLevel.Verbose()
            .Filter.ByExcluding(YankiLogging.IsProxyLibraryLine)
            .WriteTo.Sink(nodeLog);
        YankiLogging.WriteToApplicationLog(configuration.WriteTo, (sink, level) => sink.Sink(applicationLog, level));
        using Logger logger = configuration.CreateLogger();

        await RunAsync(logger, StatusCodes.Status502BadGateway, "/media/n1/rtc/v1");
        await RunAsync(logger, StatusCodes.Status504GatewayTimeout, "/media/n1/rtc/v1/validate");
        await RunAsync(logger, StatusCodes.Status502BadGateway, "/api/v1/conversations");

        Assert.Equal(
            [LogEventLevel.Warning, LogEventLevel.Warning, LogEventLevel.Error],
            nodeLog.Events.Select(e => e.Level));
        LogEvent only = Assert.Single(applicationLog.Events);
        Assert.Equal("\"/api/v1/conversations\"", only.Properties["RequestPath"].ToString());

        // YARP's categories, at Fatal even: nowhere.
        logger.ForContext(Constants.SourceContextPropertyName, "Yarp.ReverseProxy.Forwarder.HttpForwarder")
            .Fatal("Proxying to {TargetUrl}", "http://media/rtc/v1?access_token=x");
        logger.ForContext(Constants.SourceContextPropertyName, "Yarp").Error("x");
        Assert.Equal(3, nodeLog.Events.Count);
        Assert.Single(applicationLog.Events);
    }

    private static async Task RunAsync(Logger logger, int status, string path)
    {
        var diagnostics = new DiagnosticContext(logger);
        var services = new ServiceCollection()
            .AddSingleton(diagnostics)
            .AddSingleton<IDiagnosticContext>(diagnostics);
        await using ServiceProvider provider = services.BuildServiceProvider();

        var app = new ApplicationBuilder(provider);
        app.UseSerilogRequestLogging(options =>
        {
            options.GetLevel = YankiRequestLogging.GetLevel;
            options.Logger = logger;
        });
        app.Run(context =>
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?access_token=never-in-a-line");
        await app.Build()(context);
    }

    private sealed class KeepSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
