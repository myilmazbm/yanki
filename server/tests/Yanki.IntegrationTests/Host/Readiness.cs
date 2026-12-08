using System.Net;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Waits for a node the way a load balancer does: by asking its <c>/readyz</c> until it answers 200. A node that has just
/// started is not ready until its first session end poll has succeeded (api role), and its first request also builds its
/// routing, so a test that hands a node over after this wait neither races the poll nor pays the routing in its own
/// time limits.
/// </summary>
internal static class Readiness
{
    /// <summary>How long a node may take to become ready in a test.</summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Asks <c>/readyz</c> through <paramref name="client"/> until it answers 200 and returns that answer's body; throws
    /// with the node's last answer when <see cref="StartLimit"/> passes first.
    /// </summary>
    public static async Task<string> WaitAsync(HttpClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StartLimit);
        string last = "no answer";
        try
        {
            while (true)
            {
                using (HttpResponseMessage answer = await client.GetAsync(new Uri("/readyz", UriKind.Relative), limit.Token))
                {
                    string body = await answer.Content.ReadAsStringAsync(limit.Token);
                    if (answer.StatusCode == HttpStatusCode.OK)
                    {
                        return body;
                    }

                    last = $"{(int)answer.StatusCode}: {body}";
                }

                await Task.Delay(10, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The node was not ready within {StartLimit.TotalSeconds:0} s; its last answer: {last}");
        }
    }
}
