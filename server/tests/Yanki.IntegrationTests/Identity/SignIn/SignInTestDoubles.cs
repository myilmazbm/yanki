using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.IntegrationTests.Identity.SignIn;

/// <summary>Records every log line (message and exception text) of the host it is added to.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => _lines;

    public string All => string.Join('\n', _lines);

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string text = $"{logLevel} {category} [{eventId.Id}] {formatter(state, exception)}";
            if (state is IEnumerable<KeyValuePair<string, object?>> properties)
            {
                text += " {" + string.Join(", ", properties.Select(p => $"{p.Key}={p.Value}")) + "}";
            }

            if (exception is not null)
            {
                text += "\n" + exception;
            }

            owner._lines.Enqueue(text);
        }
    }
}

/// <summary>Keeps the audit rows in memory (the Negotiate tests; the LDAP tests use SQL).</summary>
internal sealed class InMemorySignInAuditLog : ISignInAuditLog
{
    private readonly Lock _gate = new();
    private readonly List<SignInAuditEntry> _entries = [];

    public IReadOnlyCollection<SignInAuditEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public ValueTask AppendAsync(SignInAuditEntry entry, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask UpdateAsync(SignInAuditEntry entry, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            int index = _entries.FindIndex(e => e.Id is not null && e.Id == entry.Id);
            _entries[index] = entry;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<SignInFailureWindow> CountLdapFailuresAsync(string nameKey, TimeSpan window, CancellationToken cancellationToken) =>
        ValueTask.FromResult(default(SignInFailureWindow));
}

/// <summary>Stands in for the sessions area: records the call and answers with the user and method (no token).</summary>
internal sealed class FakeSignInCompleter : ISignInCompleter
{
    private readonly ConcurrentQueue<(DirectoryUser User, SessionAuthMethod Method)> _calls = new();

    public IReadOnlyCollection<(DirectoryUser User, SessionAuthMethod Method)> Calls => _calls;

    /// <summary>When set, issuing the session fails with this exception.</summary>
    public Exception? Throw { get; set; }

    public Task<IResult> CompleteAsync(HttpContext context, DirectoryUser user, SessionAuthMethod method, CancellationToken cancellationToken)
    {
        _calls.Enqueue((user, method));
        if (Throw is { } exception)
        {
            return Task.FromException<IResult>(exception);
        }

        return Task.FromResult(Results.Json(new { userId = user.UserId, method = method.ToString() }));
    }
}

/// <summary>Stands in for the directory area's SID lookup.</summary>
internal sealed class FakeDirectoryUserResolver : IDirectoryUserResolver
{
    public ConcurrentDictionary<string, DirectoryUser> BySid { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Lookups { get; } = new();

    public bool Throw { get; set; }

    /// <summary>What a lookup throws while <see cref="Throw"/> is set: by default the directory area's own "unavailable".</summary>
    public Exception Failure { get; set; } = new Yanki.Identity.Directory.DirectoryUnavailableException("directory down");

    public ValueTask<DirectoryUser?> FindBySidAsync(string sid, CancellationToken cancellationToken)
    {
        Lookups.Enqueue(sid);
        if (Throw)
        {
            throw Failure;
        }

        return ValueTask.FromResult(BySid.TryGetValue(sid, out DirectoryUser? user) ? user : null);
    }

    public ValueTask<DirectoryUser?> FindByExternalIdAsync(Guid identitySourceId, string externalId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<DirectoryUser?>(null);
}

/// <summary>Stands in for the directory area's LDAP bind.</summary>
internal sealed class FakeDirectoryCredentialVerifier : IDirectoryCredentialVerifier
{
    public ConcurrentQueue<(string UserPrincipalName, string Password)> Calls { get; } = new();

    public Func<string, string, CancellationToken, ValueTask<DirectoryCredentialResult>> Handler { get; set; } =
        static (_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.InvalidCredentials, null, null));

    public ValueTask<DirectoryCredentialResult> VerifyAsync(string userPrincipalName, string password, CancellationToken cancellationToken)
    {
        Calls.Enqueue((userPrincipalName, password));
        return Handler(userPrincipalName, password, cancellationToken);
    }
}

/// <summary>
/// Replaces the Negotiate handler on the in-memory server, which cannot run SSPI: header
/// <c>X-Test-Negotiate: &lt;package&gt;;&lt;sid&gt;</c> is a completed handshake, no header is none.
/// The challenge is the real one's (401 with a bare <c>WWW-Authenticate: Negotiate</c>).
/// </summary>
internal sealed class FakeNegotiateHandler(IOptionsMonitor<NegotiateOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<NegotiateOptions>(options, logger, encoder)
{
    public const string Header = "X-Test-Negotiate";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? value = Request.Headers[Header];
        if (string.IsNullOrEmpty(value))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        string[] parts = value.Split(';');
        var identity = new ClaimsIdentity(
            parts[1].Length == 0 ? [] : [new Claim(ClaimTypes.PrimarySid, parts[1])],
            authenticationType: parts[0]);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate, "Negotiate");
        return Task.CompletedTask;
    }
}

/// <summary>Directory users for the tests; names are documentation examples.</summary>
internal static class TestUsers
{
    public static readonly Guid SourceId = Guid.Parse("6f1c3f2e-0000-4000-8000-000000000001");

    public static DirectoryUser Active(Guid? id = null) =>
        new(id ?? Guid.CreateVersion7(), SourceId, "corp.example", "user@corp.example", "Test User", UserState.Active, IsOrgAdmin: false);

    public static DirectoryUser Disabled(Guid? id = null) =>
        new(id ?? Guid.CreateVersion7(), SourceId, "corp.example", "gone@corp.example", "Gone User", UserState.Disabled, IsOrgAdmin: false);

    /// <summary>A syntactically valid SID that belongs to no real domain.</summary>
    public static string Sid(int rid) => $"S-1-5-21-1000000000-2000000000-3000000000-{rid}";
}
