using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Server;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Boots the real yanki.exe composition root in memory: the same command line, the same
/// configuration stack and the same endpoints the Windows service runs.
/// </summary>
public sealed class YankiApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>Creates the factory and pins the process environment the host reads at startup.</summary>
    public YankiApplicationFactory() => YankiTestEnvironment.Ensure();

    /// <summary>
    /// yanki.exe reports a startup failure and returns an exit code instead of throwing, so the test
    /// host would otherwise see a disposed host and throw an unrelated ObjectDisposedException. The
    /// report itself went to stderr: the failure quotes what was written there while this host started.
    /// </summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        long mark = StandardErrorTail.Mark();
        IHost host;
        bool started;
        try
        {
            host = base.CreateHost(builder);
            started = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested;
        }
        catch (ObjectDisposedException ex)
        {
            throw ExitedBeforeStart(ex, mark);
        }

        return started ? host : throw ExitedBeforeStart(null, mark);
    }

    private static InvalidOperationException ExitedBeforeStart(Exception? inner, long mark)
    {
        string written = StandardErrorTail.Since(mark);
        return new InvalidOperationException(
            written.Length == 0
                ? "yanki exited before the host started and wrote nothing to stderr meanwhile."
                : "yanki exited before the host started; stderr while it started (other hosts starting at the same time " +
                  "may have written here too):" + Environment.NewLine + written,
            inner);
    }
}
