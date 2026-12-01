using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Hosting;

namespace Yanki.Search.Hosting;

/// <summary>
/// Readiness of the search role (<c>/readyz</c>, tag <c>ready</c>). On a node without the role: healthy. On a search node:
/// healthy while the index takes queries (open, within the change table's retention, feed caught up); otherwise
/// unhealthy on a node that only searches, and degraded on a node that also serves clients (its other roles still work;
/// <c>api</c> nodes pick search targets from <c>search_nodes.ready</c>, not from this probe).
/// </summary>
public sealed class SearchNodeHealthCheck(INodeInfo node, IServiceProvider services) : IHealthCheck
{
    /// <summary>Name of the check.</summary>
    public const string Name = "search";

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!node.HasRole(NodeRole.Search))
        {
            return Task.FromResult(HealthCheckResult.Healthy("Not a search node."));
        }

        // Resolved only here: a node without the role never constructs the host.
        SearchIndexHost host = services.GetRequiredService<SearchIndexHost>();
        if (host.IsReady)
        {
            return Task.FromResult(HealthCheckResult.Healthy("The search index takes queries."));
        }

        string description = $"The search index takes no queries ({host.State}).";
        return Task.FromResult(node.HasRole(NodeRole.Api)
            ? HealthCheckResult.Degraded(description)
            : HealthCheckResult.Unhealthy(description));
    }
}
