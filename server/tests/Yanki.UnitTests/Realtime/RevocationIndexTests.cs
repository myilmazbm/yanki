using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Sessions;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Sessions;

namespace Yanki.UnitTests.Realtime;

/// <summary>
/// The registry's per-session index behind the session closer: a session's connections are found
/// without a scan, only they are closed, and a closed connection leaves no bucket behind.
/// </summary>
public sealed class RevocationIndexTests : IDisposable
{
    private readonly TestMeterFactory _meterFactory = new();
    private readonly RealtimeMetrics _metrics;
    private readonly ConnectionRegistry _registry = new();
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));

    public RevocationIndexTests() => _metrics = new RealtimeMetrics(_meterFactory);

    public void Dispose()
    {
        _metrics.Dispose();
        _meterFactory.Dispose();
    }

    [Fact]
    public void The_closer_closes_every_connection_of_an_ended_session_and_nothing_else()
    {
        Guid userId = Guid.CreateVersion7();
        Guid ended = Guid.CreateVersion7();
        ClientConnection firstTab = Register(userId, ended);
        ClientConnection secondTab = Register(userId, ended);
        ClientConnection otherSession = Register(userId, Guid.CreateVersion7());
        ClientConnection unauthenticated = CreateConnection();
        _registry.Add(unauthenticated);

        Assert.Equal(2, _registry.GetBySession(ended).Count);

        var closer = new RealtimeSessionConnectionCloser(_registry, _metrics, _time, NullLogger<RealtimeSessionConnectionCloser>.Instance);
        Assert.Equal(2, closer.CloseSessions(new HashSet<Guid> { ended, Guid.CreateVersion7() }, SessionEndReason.Revoked));

        Assert.True(firstTab.IsClosing);
        Assert.True(secondTab.IsClosing);
        Assert.False(otherSession.IsClosing);
        Assert.False(unauthenticated.IsClosing);
        Assert.True(closer.HasEnded(ended));

        // Already closing: a later poll reporting the same session asks nobody to close again.
        Assert.Equal(0, closer.CloseSessions(new HashSet<Guid> { ended }, SessionEndReason.Revoked));
    }

    [Fact]
    public void Removing_the_last_connection_of_a_session_removes_its_bucket()
    {
        Guid session = Guid.CreateVersion7();
        ClientConnection one = Register(Guid.CreateVersion7(), session);
        ClientConnection two = Register(Guid.CreateVersion7(), session);

        _registry.Remove(one);
        Assert.Same(two, Assert.Single(_registry.GetBySession(session)));
        _registry.Remove(two);
        _registry.Remove(two);
        Assert.Empty(_registry.GetBySession(session));
        Assert.Empty(_registry.EnumerateSession(session));
    }

    [Fact]
    public void Indexing_a_connection_without_a_principal_is_a_bug()
    {
        ClientConnection connection = CreateConnection();
        Assert.Throws<InvalidOperationException>(() => _registry.AttachSession(connection));
    }

    private ClientConnection Register(Guid userId, Guid sessionId)
    {
        ClientConnection connection = CreateConnection();
        connection.AttachPrincipal(new SessionPrincipal(sessionId, userId, "yanki.test", null, "u", false), "device", "web");
        _registry.Add(connection);
        _registry.AttachSession(connection);
        _registry.AttachUser(connection, userId, limit: 16);
        return connection;
    }

    private ClientConnection CreateConnection() => new(
        Guid.CreateVersion7(),
        new FakeWebSocket(),
        new RealtimeOptions(),
        _metrics,
        _time,
        NullLogger.Instance,
        "127.0.0.1");
}
