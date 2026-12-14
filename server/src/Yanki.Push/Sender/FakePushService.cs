using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>
/// M5 (T15): the fake push service for tests and the flows' runner. Registered by a test as the
/// <see cref="IPushTransport"/> in place of the relay's client (the product never registers it). It answers what the test
/// told it (any status a push service can give, a <c>Retry-After</c>, or a refusal of the transport), and records what it
/// was sent: the target, the headers and the encrypted body exactly as they would have left the node, which lets a test
/// show that a record holds no content and no key (it decrypts the body with the subscription's private key).
/// </summary>
public sealed class FakePushService : IPushTransport
{
    private readonly Lock _gate = new();
    private readonly List<FakePushRecord> _records = [];
    private readonly TimeProvider _time;
    private Func<PushRequest, PushDelivery> _answer = static _ => PushDelivery.Answered(201);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A fake on <paramref name="time"/> (the record's time).</summary>
    public FakePushService(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Everything sent so far, in order.</summary>
    public IReadOnlyList<FakePushRecord> Records
    {
        get
        {
            lock (_gate)
            {
                return [.. _records];
            }
        }
    }

    /// <summary>How the fake answers from now on (default: <c>201 Created</c>, as push services answer).</summary>
    public void AnswerWith(Func<PushRequest, PushDelivery> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        lock (_gate)
        {
            _answer = answer;
        }
    }

    /// <summary>Forgets every record.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
        }
    }

    /// <inheritdoc />
    public Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Func<PushRequest, PushDelivery> answer;
        TaskCompletionSource changed;
        lock (_gate)
        {
            _records.Add(new FakePushRecord(request.Target, request.Headers, request.Body.ToArray(), _time.GetUtcNow()));
            answer = _answer;
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        changed.TrySetResult();
        return Task.FromResult(answer(request));
    }

    /// <summary>Waits until a record satisfies <paramref name="match"/>; returns it, or null after <paramref name="timeout"/>.</summary>
    public async Task<FakePushRecord?> WaitForAsync(Func<FakePushRecord, bool> match, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(match);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                FakePushRecord? found = _records.FirstOrDefault(match);
                if (found is not null)
                {
                    return found;
                }

                changed = _changed.Task;
            }

            try
            {
                await changed.WaitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }
    }
}

/// <summary>One request the fake received, as it would have left the node.</summary>
/// <param name="Target">The push endpoint.</param>
/// <param name="Headers">The headers.</param>
/// <param name="Body">The encrypted body.</param>
/// <param name="ReceivedAt">When it arrived.</param>
public sealed record FakePushRecord(Uri Target, IReadOnlyList<PushHeaderValue> Headers, byte[] Body, DateTimeOffset ReceivedAt)
{
    /// <summary>The value of <paramref name="name"/>, or null.</summary>
    public string? Header(PushHeader name) => Headers.FirstOrDefault(h => h.Name == name)?.Value;

    /// <summary>Nothing of the target or the body.</summary>
    public override string ToString() => $"FakePushRecord {{ Headers = {Headers.Count}, BodyBytes = {Body.Length} }}";
}
