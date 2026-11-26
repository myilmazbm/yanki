using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>An enabled OIDC identity source as the sign-in uses it.</summary>
internal sealed record OidcSource(Guid Id, string Name, OidcSourceConfig Config)
{
    /// <summary>Never prints the config.</summary>
    public override string ToString() => $"OidcSource {{ Id = {Id} }}";
}

/// <summary>Reads OIDC sources and the user a hand-over names, and writes the sign-in audit entries.</summary>
internal sealed class OidcSourceStore(IServiceScopeFactory scopes, TimeProvider timeProvider)
{
    /// <summary>
    /// Audit action of every OIDC callback outcome (the outcome is in <c>data.outcome</c>). In the
    /// <c>sign_in.</c> namespace the Windows sign-in paths use (<c>sign_in.ldap.*</c>, <c>sign_in.negotiate.*</c>).
    /// </summary>
    internal const string SignInAuditAction = "sign_in.oidc";

    /// <summary>Audit action of a hand-over redemption.</summary>
    internal const string RedeemAuditAction = "sign_in.oidc_redeem";

    /// <summary>The enabled OIDC source <paramref name="id"/> with a usable config, otherwise null.</summary>
    public async Task<OidcSource?> FindEnabledAsync(Guid id, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        var row = await db.IdentitySources.AsNoTracking()
            .Where(s => s.Id == id && s.Kind == IdentitySourceKind.Oidc && s.Enabled)
            .Select(s => new { s.Id, s.Name, s.Config })
            .FirstOrDefaultAsync(cancellationToken);

        return row is not null && OidcSourceConfig.TryParse(row.Config) is { } config
            ? new OidcSource(row.Id, row.Name, config)
            : null;
    }

    /// <summary>Id and name of every enabled OIDC source, for a sign-in page.</summary>
    public async Task<IReadOnlyList<(Guid Id, string Name)>> ListEnabledAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        var rows = await db.IdentitySources.AsNoTracking()
            .Where(s => s.Kind == IdentitySourceKind.Oidc && s.Enabled)
            .OrderBy(s => s.Name)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync(cancellationToken);
        return rows.Select(static r => (r.Id, r.Name)).ToList();
    }

    /// <summary>Number of enabled OIDC sources (for <c>yanki doctor</c>).</summary>
    public async Task<int> CountEnabledAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        return await db.IdentitySources.CountAsync(s => s.Kind == IdentitySourceKind.Oidc && s.Enabled, cancellationToken);
    }

    /// <summary>
    /// The directory key of <paramref name="userId"/> (source and <c>external_id</c>), so the redemption
    /// resolves the user through <c>IDirectoryUserResolver</c> again instead of trusting a stale row.
    /// </summary>
    public async Task<(Guid IdentitySourceId, string ExternalId)?> FindDirectoryKeyAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        var row = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.ExternalId != null)
            .Select(u => new { u.IdentitySourceId, u.ExternalId })
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : (row.IdentitySourceId, row.ExternalId!);
    }

    /// <summary>
    /// Appends one audit entry. The data names the outcome and the reason, never a token, code or claim
    /// value. <paramref name="identitySourceId"/> is null when the request named no source this node
    /// can trust (a forged state, a hand-over code that does not redeem). The row carries the user's id,
    /// never a name: <c>actor_name</c> stays null, as in every audit row of the module.
    /// </summary>
    public async Task AuditAsync(
        string action,
        Guid? identitySourceId,
        Guid? userId,
        string outcome,
        IPAddress? remoteAddress,
        CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        db.AuditLogs.Add(new AuditLog
        {
            At = timeProvider.GetUtcNow().UtcDateTime,
            ActorId = userId,
            ActorName = null,
            Action = action,
            TargetType = "identity_source",
            TargetId = identitySourceId?.ToString("D"),
            IpAddress = remoteAddress?.ToString(),
            Data = JsonSerializer.Serialize(new { method = "oidc", outcome }),
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
