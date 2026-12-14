using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>
/// M5 (T15 c, K4): the inner node's own sender, used only when <c>Yanki:Push:DirectSend</c> is on (off by default; the
/// default path is the relay in the DMZ). One attempt per call, no redirect followed, the allow-list checked before
/// anything leaves the node, nothing waited past the request's deadline (<see cref="IPushTransport"/>'s promises).
/// Resolved only by <see cref="PushTransportResolver"/> when the switch is on, so with it off (or with push off) the
/// handler is never even built.
/// </summary>
public sealed class DirectPushTransport : IPushTransport, IDisposable
{
    private readonly HttpMessageInvoker _client;
    private readonly PushHostAllowList _allowList;
    private readonly TimeProvider _time;

    /// <summary>The product's handler: no redirects, no cookies, no automatic decompression.</summary>
    public DirectPushTransport(IOptions<PushOptions> options, TimeProvider time)
        : this(options, time, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
    {
    }

    /// <summary>With a handler of the caller's (tests).</summary>
    internal DirectPushTransport(IOptions<PushOptions> options, TimeProvider time, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        _allowList = new PushHostAllowList(options.Value.AllowedHosts ?? []);
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _client = new HttpMessageInvoker(handler, disposeHandler: true);
    }

    /// <inheritdoc />
    public async Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PushRefusal refusal = _allowList.Check(request.Target);
        if (refusal != PushRefusal.None)
        {
            return PushDelivery.Refused(refusal);
        }

        TimeSpan left = request.Deadline - _time.GetUtcNow();
        if (left <= TimeSpan.Zero)
        {
            return PushDelivery.Refused(PushRefusal.Deadline);
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, request.Target);
        var content = new ByteArrayContent(request.Body.ToArray());
        message.Content = content;
        foreach (PushHeaderValue header in request.Headers)
        {
            switch (header.Name)
            {
                case PushHeader.ContentEncoding:
                    content.Headers.ContentEncoding.Add(header.Value);
                    break;
                case PushHeader.ContentType:
                    content.Headers.ContentType = MediaTypeHeaderValue.Parse(header.Value);
                    break;
                case PushHeader.Ttl:
                    message.Headers.TryAddWithoutValidation("TTL", header.Value);
                    break;
                case PushHeader.Urgency:
                    message.Headers.TryAddWithoutValidation("Urgency", header.Value);
                    break;
                case PushHeader.Topic:
                    message.Headers.TryAddWithoutValidation("Topic", header.Value);
                    break;
                case PushHeader.Authorization:
                    message.Headers.TryAddWithoutValidation("Authorization", header.Value);
                    break;
                default:
                    break;
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(left);
        try
        {
            using HttpResponseMessage response = await _client.SendAsync(message, deadline.Token);
            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                return PushDelivery.Refused(PushRefusal.Redirect);
            }

            return PushDelivery.Answered(status, RetryAfter(response.Headers.RetryAfter));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return PushDelivery.Refused(PushRefusal.Deadline);
        }
        catch (HttpRequestException)
        {
            return PushDelivery.Refused(PushRefusal.Unreachable);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();

    private TimeSpan? RetryAfter(RetryConditionHeaderValue? value)
    {
        if (value?.Delta is { } delta)
        {
            return delta;
        }

        if (value?.Date is { } date)
        {
            TimeSpan wait = date - _time.GetUtcNow();
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }
}
