using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Hosting;

namespace Yanki.Media.Nodes;

/// <summary>
/// Readiness of the media nodes (<c>/readyz</c>, tag <c>ready</c>; M5 exit line 12, T6). Never unhealthy: with no healthy
/// media node the api node stays ready as <em>degraded</em> (HTTP 200), calls answer 503 and chat goes on (the pattern
/// of M4's file share). No node configured, or not an api node: healthy.
/// </summary>
public sealed class MediaHealthCheck(MediaNodeRegistry nodes, INodeInfo node) : IHealthCheck
{
    /// <summary>Name of the check.</summary>
    public const string Name = "media-nodes";

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!nodes.AnyConfigured)
        {
            return Task.FromResult(HealthCheckResult.Healthy("No media node is configured: calls are off on this node."));
        }

        if (!node.HasRole(NodeRole.Api))
        {
            return Task.FromResult(HealthCheckResult.Healthy("Not an api node: media nodes are not used here."));
        }

        int healthy = nodes.HealthyNames().Count;
        int configured = nodes.Names.Count;
        string counts = string.Create(CultureInfo.InvariantCulture, $"{healthy} of {configured}");
        return Task.FromResult(healthy == 0
            ? HealthCheckResult.Degraded($"No media node is healthy ({counts}): calls answer 503; chat is not affected.")
            : HealthCheckResult.Healthy($"Media nodes healthy: {counts}."));
    }
}
