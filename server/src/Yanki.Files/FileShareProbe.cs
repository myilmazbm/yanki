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
            await CleanUpAsync(store, key, moved).ConfigureAwait(false);

            // A store call over its limit (m4-share-silence) is the check's own time-out, whichever step it was in.
            return ex.InnerException is TimeoutException
                ? Fail(ShareProbeStep.Timeout, null, started, ex.Message)
                : Fail(step, (ex.InnerException ?? ex).HResult, started, ex.Message);
        }
    }

    private static FileShareProbeResult Fail(ShareProbeStep step, int? code, long started, string error) =>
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
