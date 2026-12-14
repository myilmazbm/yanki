using System.Globalization;
using Yanki.Core.Configuration;

namespace Yanki.Server.Hosting;

/// <summary>One TCP port the node listens on, with the setting it comes from.</summary>
/// <param name="Port">The port.</param>
/// <param name="Setting">The setting an administrator changes, as a readable text (<c>Yanki:Server:Urls entry 'https://+:8443'</c>).</param>
/// <param name="Mesh">True for the mesh port.</param>
internal sealed record ListenPoint(int Port, string Setting, bool Mesh);

/// <summary>
/// Every TCP port a node opens, in every role: each client url (<c>Yanki:Server:Urls</c>, replaced by <c>--urls</c>; every
/// role serves <c>/healthz</c> and <c>/readyz</c> there, the api role also clients), on an api or search node with the
/// mesh enabled the mesh port (<see cref="HostingPlan.MeshListener"/>) and, on a push relay, the relay port (M5,
/// <see cref="HostingPlan.RelayListener"/>). Nothing else of the node listens: metrics go to SQL,
/// health is served on the client urls. Read by the start (to name the setting of a refused bind) and by <c>yanki doctor</c>.
/// </summary>
internal static class ListenPoints
{
    /// <summary>The node's listen ports. A url with port 0 (any free port, tests) or a unix socket is left out.</summary>
    /// <param name="urls">The client urls, after <c>--urls</c>.</param>
    /// <param name="urlsFromCommandLine">True when <c>--urls</c> gave them.</param>
    /// <param name="plan">The hosting plan.</param>
    /// <param name="cluster">The cluster options (the mesh listen address).</param>
    /// <param name="push">The push options (M5: the relay port's listen address), or null.</param>
    public static IReadOnlyList<ListenPoint> Of(IEnumerable<string> urls, bool urlsFromCommandLine, HostingPlan plan, ClusterOptions cluster, PushOptions? push = null)
    {
        ArgumentNullException.ThrowIfNull(urls);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(cluster);

        var points = new List<ListenPoint>();
        string source = urlsFromCommandLine ? "--urls entry" : "Yanki:Server:Urls entry";
        foreach (string url in urls)
        {
            BindingAddress address;
            try
            {
                address = BindingAddress.Parse(url);
            }
            catch (FormatException)
            {
                continue;
            }

            if (!address.IsUnixPipe && address.Port > 0)
            {
                points.Add(new ListenPoint(address.Port, $"{source} '{url}'", Mesh: false));
            }
        }

        if (plan.MeshListener)
        {
            string on = string.IsNullOrWhiteSpace(cluster.MeshListenAddress)
                ? string.Empty
                : $" on {ClusterOptions.SectionName}:{nameof(ClusterOptions.MeshListenAddress)} {cluster.MeshListenAddress.Trim()}";
            points.Add(new ListenPoint(
                plan.MeshPort,
                string.Create(CultureInfo.InvariantCulture, $"{ClusterOptions.SectionName}:{nameof(ClusterOptions.MeshPort)} {plan.MeshPort}{on}"),
                Mesh: true));
        }

        if (plan.RelayListener)
        {
            string? listen = push?.Relay?.ListenAddress;
            string on = string.IsNullOrWhiteSpace(listen) ? string.Empty : $" on Yanki:Push:Relay:ListenAddress {listen.Trim()}";
            points.Add(new ListenPoint(
                plan.RelayPort,
                string.Create(CultureInfo.InvariantCulture, $"Yanki:Push:Relay:Port {plan.RelayPort}{on}"),
                Mesh: false));
        }

        return points;
    }

    /// <summary>True when <c>--urls</c> gives the client urls (the same reading as <see cref="YankiHostFactory.ResolveUrls"/>).</summary>
    /// <param name="arguments">The command line values.</param>
    public static bool UrlsFromCommandLine(HostStartupArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return arguments.Urls.Any(static value =>
            value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > 0);
    }
}
