using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Provider metadata and signing keys per source, fetched over https from the discovery document,
/// cached for <see cref="OidcOptions.MetadataRefreshInterval"/>, and fetched again early when a token is
/// signed with a key the cache does not know (key rotation), at most once per
/// <see cref="OidcOptions.MinimumForcedRefreshInterval"/>.
/// </summary>
/// <remarks>
/// A fetch is shared by every caller that needs it and is bounded by the backchannel client's timeout,
/// not by any one caller's cancellation. A failed fetch is not cached.
/// </remarks>
internal sealed class OidcMetadataCache(
    IHttpClientFactory httpClients,
    IOptions<OidcOptions> options,
    TimeProvider timeProvider)
{
    /// <summary>Name of the backchannel <see cref="HttpClient"/>: no redirects, no cookies, a timeout.</summary>
    internal const string HttpClientName = "Yanki.Identity.Oidc";

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly Lock _lock = new();

    /// <summary>The metadata of <paramref name="sourceId"/>; <paramref name="forceRefresh"/> asks for a fresh copy (rate limited).</summary>
    public async Task<OpenIdConnectConfiguration> GetAsync(
        Guid sourceId,
        string metadataAddress,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_lock)
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            OidcOptions settings = options.Value;
            bool stale = !_entries.TryGetValue(sourceId, out Entry? current) ||
                         !string.Equals(current.Address, metadataAddress, StringComparison.Ordinal) ||
                         current.Fetch.IsFaulted || current.Fetch.IsCanceled ||
                         now - current.StartedAt >= settings.MetadataRefreshInterval ||
                         (forceRefresh && now - current.StartedAt >= settings.MinimumForcedRefreshInterval);
            if (stale)
            {
                current = new Entry(metadataAddress, now, FetchAsync(metadataAddress));
                _entries[sourceId] = current;
            }

            entry = current!;
        }

        return await entry.Fetch.WaitAsync(cancellationToken);
    }

    private async Task<OpenIdConnectConfiguration> FetchAsync(string metadataAddress)
    {
        // Leave the lock before any I/O.
        await Task.Yield();
        HttpClient client = httpClients.CreateClient(HttpClientName);
        var retriever = new HttpDocumentRetriever(client) { RequireHttps = true };
        return await OpenIdConnectConfigurationRetriever.GetAsync(metadataAddress, retriever, CancellationToken.None);
    }

    private sealed record Entry(string Address, DateTimeOffset StartedAt, Task<OpenIdConnectConfiguration> Fetch);
}
