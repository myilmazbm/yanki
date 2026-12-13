using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Hosting;
using Yanki.Server.Endpoints;
using Yanki.Server.Logging;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// m4-closing-debts, the lead's decision: the request log's level says what happened. Through Serilog's own request
/// logging middleware with the node's level rule and a sink of the test's: a 503 is a deliberate "try again later"
/// (Warning), every other 5xx and every unhandled exception stay Error, a response the node cut on purpose carries the mark
/// and is Warning with the status it sent, an ordinary answer is Information as before.
/// </summary>
public sealed class RequestLogLevelTests
{
    [Fact]
    public async Task Each_kind_of_ending_is_written_at_the_level_that_says_what_happened()
    {
        LogEvent ok = await RequestLineAsync(static _ => Task.CompletedTask);
        Assert.Equal(LogEventLevel.Information, ok.Level);
        Assert.False(ok.Properties.ContainsKey(YankiRequestLogging.CutProperty));
        Assert.Equal("200", ok.Properties["StatusCode"].ToString());

        LogEvent unavailable = await RequestLineAsync(static context => Answer(context, StatusCodes.Status503ServiceUnavailable));
        Assert.Equal(LogEventLevel.Warning, unavailable.Level);
        Assert.False(unavailable.Properties.ContainsKey(YankiRequestLogging.CutProperty));

        Assert.Equal(LogEventLevel.Error, (await RequestLineAsync(static context => Answer(context, StatusCodes.Status500InternalServerError))).Level);
        Assert.Equal(LogEventLevel.Error, (await RequestLineAsync(static context => Answer(context, StatusCodes.Status502BadGateway))).Level);
        Assert.Equal(LogEventLevel.Error, (await RequestLineAsync(static context => Answer(context, StatusCodes.Status504GatewayTimeout))).Level);
        Assert.Equal(LogEventLevel.Information, (await RequestLineAsync(static context => Answer(context, StatusCodes.Status404NotFound))).Level);

        // An unhandled exception is Error even when the request had set 503 before it threw.
        LogEvent thrown = await RequestLineAsync(static context =>
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            throw new InvalidOperationException("boom");
        });
        Assert.Equal(LogEventLevel.Error, thrown.Level);
        Assert.IsType<InvalidOperationException>(thrown.Exception);

        // A response cut on purpose: marked with the reason, Warning, its status as sent.
        LogEvent cut = await RequestLineAsync(static context =>
        {
            YankiRequestLogging.MarkCut(context, YankiRequestLogging.CutShareUnavailable);
            return Task.CompletedTask;
        });
        Assert.Equal(LogEventLevel.Warning, cut.Level);
        Assert.Equal("\"file share unavailable\"", cut.Properties[YankiRequestLogging.CutProperty].ToString());
        Assert.Equal("200", cut.Properties["StatusCode"].ToString());

        // A cut request that then threw is an unhandled exception: Error.
        LogEvent cutThenThrown = await RequestLineAsync(static context =>
        {
            YankiRequestLogging.MarkCut(context, YankiRequestLogging.CutShareUnavailable);
            throw new InvalidOperationException("boom");
        });
        Assert.Equal(LogEventLevel.Error, cutThenThrown.Level);

        // A probe's line stays below every level the node writes, whatever it answers (m4-lab2-findings).
        Assert.Equal(
            LogEventLevel.Verbose,
            (await RequestLineAsync(static context => Answer(context, StatusCodes.Status503ServiceUnavailable), YankiEndpoints.ReadinessPath)).Level);
    }

    [Fact]
    public async Task The_application_log_holds_back_the_lines_of_a_503_and_of_a_cut_and_the_nodes_own_log_keeps_all_four()
    {
        // D2: the node's composition of the Application log's sink (YankiLogging.WriteToApplicationLog) next to a sink that
        // stands for the node's own log, both behind the real request logging middleware.
        var nodeLog = new KeepSink();
        var applicationLog = new KeepSink();
        LoggerConfiguration configuration = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(nodeLog);
        YankiLogging.WriteToApplicationLog(configuration.WriteTo, (sink, level) => sink.Sink(applicationLog, level));
        using Logger logger = configuration.CreateLogger();

        await RunAsync(logger, static context => Answer(context, StatusCodes.Status500InternalServerError));
        await RunAsync(logger, static _ => throw new InvalidOperationException("boom"));
        await RunAsync(logger, static context => Answer(context, StatusCodes.Status503ServiceUnavailable));
        await RunAsync(logger, static context =>
        {
            YankiRequestLogging.MarkCut(context, YankiRequestLogging.CutShareUnavailable);
            return Task.CompletedTask;
        });

        Assert.Equal(4, nodeLog.Events.Count);
        Assert.All(nodeLog.Events, e => Assert.Equal(YankiLogging.RequestLogCategory, e.Properties["SourceContext"].ToString().Trim('"')));
        Assert.Equal(
            [LogEventLevel.Error, LogEventLevel.Error, LogEventLevel.Warning, LogEventLevel.Warning],
            nodeLog.Events.Select(e => e.Level));

        Assert.Equal(2, applicationLog.Events.Count);
        Assert.Equal("500", applicationLog.Events[0].Properties["StatusCode"].ToString());
        Assert.Null(applicationLog.Events[0].Exception);
        Assert.IsType<InvalidOperationException>(applicationLog.Events[1].Exception);
    }

    private static Task Answer(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    /// <summary>Runs one request through the request logging middleware configured as the node configures it.</summary>
    private static async Task<LogEvent> RequestLineAsync(RequestDelegate endpoint, string path = "/api/v1/conversations")
    {
        var sink = new KeepSink();
        using Logger logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        await RunAsync(logger, endpoint, path);
        return Assert.Single(sink.Events);
    }

    /// <summary>Runs one request through the request logging middleware, writing to <paramref name="logger"/>.</summary>
    private static async Task RunAsync(Logger logger, RequestDelegate endpoint, string path = "/api/v1/conversations")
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
        app.Run(endpoint);
        RequestDelegate pipeline = app.Build();

        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        try
        {
            await pipeline(context);
        }
        catch (InvalidOperationException)
        {
            // The middleware logs the exception and lets it go on to the exception handler; there is none here.
        }
    }

    private sealed class KeepSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
