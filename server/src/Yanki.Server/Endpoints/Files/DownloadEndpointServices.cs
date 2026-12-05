namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// Everything the download handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m4-files-download owns this file: it adds constructor parameters (the blob store, the download authorization read) as the
/// bodies need them. Singleton, registered by <see cref="FileEndpoints.AddYankiFileEndpoints"/>.
/// </summary>
public sealed class DownloadEndpointServices(TimeProvider time, ILogger<DownloadEndpointServices> logger)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of these endpoints (the reason of a 503; never a file name).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}
