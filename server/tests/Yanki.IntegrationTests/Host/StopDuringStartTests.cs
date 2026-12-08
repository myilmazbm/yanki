using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// M4 (m4-lab-findings (a)): a stop that arrives while the node is still starting is a requested stop. The serve path
/// (<see cref="ServeCommand.ServeAsync"/>) ends with 0, the exit monitor counts no service as failed and writes no event
/// 3851, whatever moment of the start the stop arrives at; a start that fails for its own reason is still a failure.
/// The laboratory saw the defect on a real service twice: <c>Stop-Service</c> in the node's first second ended the
/// process through 3851 and the service manager restarted it.
/// </summary>
public sealed class StopDuringStartTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private const string FailedEvent = "\"Id\":3851";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "stopstart-" + Guid.NewGuid().ToString("N"));

    public enum Moment
    {
        /// <summary>Before the modules' hosted services start (most background services then start with a cancelled token).</summary>
        BeforeTheModules,

        /// <summary>After every module's hosted service started, before Kestrel binds its listener.</summary>
        BeforeTheListener,

        /// <summary>After the listener is bound, while the host is still running the services' <c>StartedAsync</c>.</summary>
        AfterTheListener,
    }

    public void Dispose() => RoleHost.DeleteDataDirectory(_dataDirectory);

    [Theory]
    [InlineData(Moment.BeforeTheModules)]
    [InlineData(Moment.BeforeTheListener)]
    [InlineData(Moment.AfterTheListener)]
    public async Task A_stop_during_the_start_ends_with_0_and_counts_no_service_as_failed(Moment moment)
    {
        int exitCode;
        HostExitMonitor monitor;
        await using (var app = Build(
            early: moment == Moment.BeforeTheModules ? services => services.AddHostedService(static sp => new Stopper(sp, inStarted: false)) : null,
            late: moment switch
            {
                Moment.BeforeTheListener => services => services.AddHostedService(static sp => new Stopper(sp, inStarted: false)),
                Moment.AfterTheListener => services => services.AddHostedService(static sp => new Stopper(sp, inStarted: true)),
                _ => null,
            }))
        {
            monitor = app.Services.GetRequiredService<HostExitMonitor>();
            exitCode = await ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit);
        }

        // FailedSource is set exactly when 3851 is written; the log is read as well, after it had time to reach the file.
        Assert.Equal((ExitCode.Success, (string?)null), (exitCode, monitor.FailedSource));
        Assert.DoesNotContain(FailedEvent, await ReadLogAsync(waitFor: null));
    }

    [Fact]
    public async Task A_background_service_that_fails_during_the_start_still_ends_the_node_with_4_and_3851()
    {
        int exitCode;
        HostExitMonitor monitor;
        await using (var app = Build(early: static services => services.AddHostedService<FailsAtOnce>(), late: null))
        {
            monitor = app.Services.GetRequiredService<HostExitMonitor>();
            exitCode = await ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit);
        }

        Assert.Equal((ExitCode.ServiceFailed, nameof(FailsAtOnce)), (exitCode, monitor.FailedSource));
        Assert.Contains(FailedEvent, await ReadLogAsync(waitFor: FailedEvent));
    }

    [Fact]
    public async Task A_start_that_fails_or_is_cancelled_for_its_own_reason_is_not_a_requested_stop()
    {
        // A hosted service that cannot start (a port in use is the same path: Kestrel's start throws) keeps its exception:
        // the command line reports it and ends with its own code.
        await using (var app = Build(early: static services => services.AddHostedService(static _ => new ThrowsOnStart(new IOException("in use on purpose"))), late: null))
        {
            await Assert.ThrowsAsync<IOException>(() => ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit));
        }

        // A cancellation that is not the host's stop is not mapped to 0.
        await using (var app = Build(early: static services => services.AddHostedService(static _ => new ThrowsOnStart(new OperationCanceledException("own timeout"))), late: null))
        {
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit));
            Assert.IsType<OperationCanceledException>(thrown.InnerException);
        }
    }

    private Microsoft.AspNetCore.Builder.WebApplication Build(Action<IServiceCollection>? early, Action<IServiceCollection>? late) =>
        RoleHost.Build("all", _dataDirectory, early, late);

    /// <summary>
    /// The node's log files as text (the error level and above: 3851 is Critical). The host's file sink may finish writing
    /// a moment after the host is disposed (as every host test of the suite knows), so the text is read until it contains
    /// <paramref name="waitFor"/> (at most 10 s), or after a 2 s settle when nothing is awaited.
    /// </summary>
    private async Task<string> ReadLogAsync(string? waitFor)
    {
        var until = DateTime.UtcNow + (waitFor is null ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(10));
        string text = await ReadLogOnceAsync();
        while (DateTime.UtcNow < until && (waitFor is null || !text.Contains(waitFor, StringComparison.Ordinal)))
        {
            await Task.Delay(200);
            text = await ReadLogOnceAsync();
        }

        return text;
    }

    private async Task<string> ReadLogOnceAsync()
    {
        string directory = Path.Combine(_dataDirectory, "logs");
        var text = new System.Text.StringBuilder();
        foreach (string file in Directory.Exists(directory) ? Directory.GetFiles(directory, "*.log") : [])
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text.Append(await reader.ReadToEndAsync());
        }

        return text.ToString();
    }

    /// <summary>Asks the host to stop, as the service manager does, in its start or in its <c>StartedAsync</c>.</summary>
    private sealed class Stopper(IServiceProvider services, bool inStarted) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!inStarted)
            {
                services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            }

            return Task.CompletedTask;
        }

        public Task StartedAsync(CancellationToken cancellationToken)
        {
            if (inStarted)
            {
                services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            }

            return Task.CompletedTask;
        }

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailsAtOnce : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("Fails at once, on purpose.");
        }
    }

    private sealed class ThrowsOnStart(Exception exception) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.FromException(exception);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
