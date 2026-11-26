using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.Secrets;

/// <summary>
/// Finds keys in the cluster key ring that were stored without encryption. Development writes such
/// keys by design (no descriptor); if the same database later runs with a descriptor, the key manager
/// would keep such a key as the default until it expires, and every secret protected with it would be
/// readable by anyone who can read SQL. In protected mode the secret protector and the doctor check
/// therefore refuse to work while such a key exists (see <c>docs/identity.md</c>).
/// </summary>
/// <remarks>
/// Refused, not revoked: revoking would silently change shared cluster state from a configuration
/// switch, and would make whatever the key protected unreadable without anyone deciding so. The
/// operator removes the rows and re-enters the secrets on purpose; the message says how.
/// </remarks>
internal sealed class KeyRingInspector(IServiceScopeFactory scopes)
{
    /// <summary>The refusal text, with the remedy.</summary>
    internal static string UnprotectedKeysProblem(int count) =>
        $"The key ring holds {count} key(s) stored WITHOUT encryption (written while no protection descriptor was configured); " +
        "anyone who can read the database can use them. Delete those rows (DELETE FROM data_protection_keys WHERE xml NOT LIKE '%encryptedSecret%'), " +
        "restart every node, then re-enter the identity secrets that were stored while they were in use.";

    /// <summary>Number of key elements without an encrypted secret.</summary>
    public async Task<int> CountUnprotectedKeysAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();

        List<string> rows = await db.Set<DataProtectionKey>().Select(key => key.Xml).ToListAsync(cancellationToken);
        return rows.Count(static xml => IsUnprotectedKey(XElement.Parse(xml)));
    }

    /// <summary>A <c>key</c> element whose descriptor carries no <c>encryptedSecret</c>; revocation elements are not keys.</summary>
    internal static bool IsUnprotectedKey(XElement element) =>
        element.Name.LocalName == "key" &&
        !element.Descendants().Any(static e => e.Name.LocalName == "encryptedSecret");
}
