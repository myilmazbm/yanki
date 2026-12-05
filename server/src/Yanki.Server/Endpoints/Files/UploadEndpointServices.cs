namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// Everything the upload handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m4-files-upload owns this file: it adds constructor parameters (the blob store, the upload store, the membership read) as the
/// bodies need them. Singleton, registered by <see cref="FileEndpoints.AddYankiFileEndpoints"/>.
/// </summary>
public sealed class UploadEndpointServices(TimeProvider time, ILogger<UploadEndpointServices> logger)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of these endpoints (the reason of a 503; never a file name).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}
