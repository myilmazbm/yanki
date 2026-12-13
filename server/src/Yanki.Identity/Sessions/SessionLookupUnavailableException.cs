namespace Yanki.Identity.Sessions;

/// <summary>
/// The session lookup cannot be trusted yet on this node (its end poll has not succeeded once): temporarily unavailable,
/// answered 503 (<see cref="SessionAuthenticator"/>). An <see cref="InvalidOperationException"/>, as before, so a caller
/// that catches that still does; its own type tells it from a defect's (<see cref="DependencyFailures"/>).
/// </summary>
internal sealed class SessionLookupUnavailableException : InvalidOperationException
{
    public SessionLookupUnavailableException()
        : base("The session lookup is not available yet on this node.")
    {
    }

    public SessionLookupUnavailableException(string message)
        : base(message)
    {
    }

    public SessionLookupUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
