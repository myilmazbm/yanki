using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.Secrets;

/// <summary>
/// Data Protection key storage in <c>data_protection_keys</c>, so every node sees the same key ring.
/// Append-only: a key row is never updated or deleted, because a retired key still decrypts what it
/// once protected (and an expired key is simply no longer used for new data).
/// </summary>
/// <remarks>
/// <see cref="IXmlRepository"/> is synchronous by design. The key manager calls it when it loads or
/// rolls the key ring (at first use and about once a day), never per request, so these are plain
/// synchronous database calls, not sync-over-async.
/// </remarks>
internal sealed class SqlXmlRepository(IServiceScopeFactory scopes, TimeProvider timeProvider) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using IServiceScope scope = scopes.CreateScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();

        return db.Set<DataProtectionKey>()
            .OrderBy(key => key.CreatedAt)
            .Select(key => key.Xml)
            .AsEnumerable()
            .Select(static xml => XElement.Parse(xml))
            .ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);

        using IServiceScope scope = scopes.CreateScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();

        db.Set<DataProtectionKey>().Add(new DataProtectionKey
        {
            FriendlyName = friendlyName,
            Xml = element.ToString(SaveOptions.DisableFormatting),
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
        });
        db.SaveChanges();
    }
}
