using System.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Files;

namespace Yanki.Files;

/// <summary>Outcome of one <see cref="FileShareProbe"/> run.</summary>
/// <param name="Available">Every step passed.</param>
/// <param name="FailedStep">The step that failed; null when every step passed.</param>
/// <param name="ErrorCode">HRESULT of the failure, when an exception carried one.</param>
/// <param name="Elapsed">Duration of the whole run.</param>
/// <param name="Error">One English line about the failure (keys at most, never a user's file name).</param>
public sealed record FileShareProbeResult(bool Available, ShareProbeStep? FailedStep, int? ErrorCode, TimeSpan Elapsed, string? Error)
{
    /// <summary>
    /// True when the check could not run (its own worker is still held by a call of an earlier check that has not returned,
    /// or by the close of that call's handle waiting behind it): it found nothing about the share. Such a check does not
    /// wait for the worker. <see cref="Available"/> is false and <see cref="FailedStep"/> null; the node's
    /// monitor keeps the share's status, its events and its record as they were.
    /// </summary>
    public bool NotRun { get; init; }

    /// <summary>A probe that did not finish within <paramref name="timeout"/>.</summary>
    public static FileShareProbeResult TimedOut(TimeSpan timeout) =>
        new(false, ShareProbeStep.Timeout, null, timeout, $"The share check did not finish within {timeout.TotalSeconds:0} s.");
}

/// <summary>
/// The share check (M4 exit criterion 10): through the store's own calls, with the identity of the process, under
/// <c>probe/</c>: the root is there, an object is created and written, flushed, renamed, read back and deleted. Used by
/// the node's monitor (service identity) and by <c>yanki doctor</c> (the identity doctor runs as).
/// </summary>
public static class FileShareProbe
{
    /// <summary>Bytes written by the probe.</summary>
    public const int PayloadBytes = 4096;

    /// <summary>Runs the check. Never throws for a store failure; cancellation propagates.</summary>
    public static async Task<FileShareProbeResult> RunAsync(IBlobStore store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);

        // The check's calls run on its own lane, never behind request calls (m4-share-silence, the lead's decision D1): it
        // measures the share, not the requests' queue. Ends with this method.
        ShareBlobStore.EnterCheckLane();
        string key = BlobKeys.Probe();
        string moved = key + "-moved";
        var step = ShareProbeStep.Root;
        long started = Stopwatch.GetTimestamp();
        try
        {
            // A missing or unreachable root throws BlobStoreUnavailableException here.
            _ = await store.GetInfoAsync(key, cancellationToken).ConfigureAwait(false);

            step = ShareProbeStep.Write;
            await store.CreateTemporaryAsync(key, cancellationToken).ConfigureAwait(false);
            var payload = new byte[PayloadBytes];
            Random.Shared.NextBytes(payload);
            IBlobWriter writer = await store.OpenWriterAsync(key, cancellationToken).ConfigureAwait(false);
            await using (writer.ConfigureAwait(false))
            {
                await writer.WriteAsync(0, payload, cancellationToken).ConfigureAwait(false);
                step = ShareProbeStep.Flush;
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            step = ShareProbeStep.Rename;
            _ = await store.MoveAsync(key, moved, cancellationToken).ConfigureAwait(false);

            step = ShareProbeStep.Read;
            var read = new byte[PayloadBytes];
            Stream stream = await store.OpenReadAsync(moved, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                await stream.ReadExactlyAsync(read, cancellationToken).ConfigureAwait(false);
            }

            if (!read.AsSpan().SequenceEqual(payload))
            {
                return Fail(step, null, started, "The bytes read back differ from the bytes written.");
            }

            step = ShareProbeStep.Delete;
            _ = await store.DeleteAsync(moved, cancellationToken).ConfigureAwait(false);
            return new FileShareProbeResult(true, null, null, Stopwatch.GetElapsedTime(started), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // "No free worker" is never evidence about the share. At the check's first call it means the check's own worker
            // is still held by a call of an earlier check that has not returned (or by the close of that call's handle,
            // waiting behind it): the check did not run; it reports so and turns nothing. At a later step the lane was taken
            // during this check, by this check's own call over its limit (a close, which does not throw): the check met the
            // silence, and that is its time-out.
            if (ex.InnerException is ShareCallTimeoutException { Ran: false })
            {
                return step == ShareProbeStep.Root
                    ? Fail(null, null, started, "The share check could not run: its own worker is still held by a call of an earlier check that has not returned.") with { NotRun = true }
                    : Fail(ShareProbeStep.Timeout, null, started, "A call of the share check did not return within its limit.");
            }

            // A store call over its limit (m4-share-silence) is the check's own time-out, whichever step it was in. Its
            // clean-up is skipped: on a silent share each delete would wait up to two limits more and hold a worker for the
            // SMB client's own time-out, at every interval of an outage. A probe object left behind is harmless (unique key,
            // 4 KiB, the sweeper does not touch probe/).
            if (ex.InnerException is TimeoutException)
            {
                return Fail(ShareProbeStep.Timeout, null, started, ex.Message);
            }

            await CleanUpAsync(store, key, moved).ConfigureAwait(false);
            return Fail(step, (ex.InnerException ?? ex).HResult, started, ex.Message);
        }
    }

    private static FileShareProbeResult Fail(ShareProbeStep? step, int? code, long started, string error) =>
        new(false, step, code, Stopwatch.GetElapsedTime(started), error);

    private static async Task CleanUpAsync(IBlobStore store, string key, string moved)
    {
        foreach (string leftover in new[] { key, moved })
        {
            try
            {
                _ = await store.DeleteAsync(leftover, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a leftover probe object is harmless and the sweeper does not touch probe/.
            }
        }
    }
}
