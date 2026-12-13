using Yanki.Core.Domain;
using Yanki.Core.Files;

namespace Yanki.Files;

/// <summary>
/// The node's <see cref="IFileShareStatus"/>: written by <see cref="FileShareMonitor"/> after every probe and by
/// <see cref="ShareBlobStore"/> when a call finds the share gone; read by file endpoints, the readiness check and jobs.
/// </summary>
public sealed class FileShareStatus : IFileShareStatus
{
    private readonly Lock _gate = new();
    private FileShareState _state = FileShareState.Unknown;
    private DateTimeOffset? _checkedAt;
    private TimeSpan? _latency;
    private FileShareProbeResult? _last;
    private FileShareProbeResult? _callOutage;
    private bool _timeoutOpen;
    private TaskCompletionSource _callOutageSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <inheritdoc />
    public FileShareState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <inheritdoc />
    public DateTimeOffset? CheckedAt
    {
        get
        {
            lock (_gate)
            {
                return _checkedAt;
            }
        }
    }

    /// <inheritdoc />
    public TimeSpan? Latency
    {
        get
        {
            lock (_gate)
            {
                return _latency;
            }
        }
    }

    /// <summary>The last probe's result, or null before the first.</summary>
    public FileShareProbeResult? LastProbe
    {
        get
        {
            lock (_gate)
            {
                return _last;
            }
        }
    }

    /// <inheritdoc />
    public void ReportUnavailable() => _ = ReportUnavailable(ShareProbeStep.Root, errorCode: null);

    /// <summary>
    /// A store call found the share unreachable (<see cref="ShareBlobStore"/>): marks it unavailable at once and, when that
    /// changes the node's known state, keeps what the call found for <see cref="FileShareMonitor"/>, which records it in
    /// <c>file_share_checks</c> (M4, m4-lab2-findings: <c>yanki doctor</c> no longer shows the last probe's "OK" for a node
    /// that already answers 503). Only a change of state is kept and signalled, never a call; a call that succeeds never
    /// comes here.
    /// </summary>
    /// <param name="step">Where the call failed, as the probe's steps name it (a missing or unreachable root: <see cref="ShareProbeStep.Root"/>).</param>
    /// <param name="errorCode">The HRESULT of the failure, when there was one.</param>
    /// <returns>True when this call changed the node's known state (the first call of an outage).</returns>
    public bool ReportUnavailable(ShareProbeStep step, int? errorCode)
    {
        lock (_gate)
        {
            if (_state is FileShareState.NotConfigured or FileShareState.Unavailable)
            {
                return false;
            }

            _state = FileShareState.Unavailable;
            _timeoutOpen |= step == ShareProbeStep.Timeout;
            _callOutage = new FileShareProbeResult(
                false,
                step,
                errorCode,
                TimeSpan.Zero,
                step == ShareProbeStep.Timeout ? "A file call did not return within its limit." : "A file call found the share unreachable.");
            _callOutageSignal.TrySetResult();
            return true;
        }
    }

    /// <summary>Marks the share unavailable without a record (the monitor's own probe is still blocked; the probe's rule decides).</summary>
    internal void MarkUnavailable()
    {
        lock (_gate)
        {
            if (_state != FileShareState.NotConfigured)
            {
                _state = FileShareState.Unavailable;
            }
        }
    }

    /// <summary>Completes when a store call has changed the known state to unavailable (<see cref="TakeCallOutage"/>).</summary>
    internal Task CallOutageSignal
    {
        get
        {
            lock (_gate)
            {
                return _callOutageSignal.Task;
            }
        }
    }

    /// <summary>
    /// What the last store call found when it changed the state to unavailable, once; null when nothing is waiting or a probe
    /// has recorded the share's state since (the probe's result is then the newer word).
    /// </summary>
    internal FileShareProbeResult? TakeCallOutage()
    {
        lock (_gate)
        {
            FileShareProbeResult? found = _state == FileShareState.Unavailable ? _callOutage : null;
            _callOutage = null;
            if (_callOutageSignal.Task.IsCompleted)
            {
                _callOutageSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return found;
        }
    }

    /// <summary>
    /// True once after a store call over its limit made the share unavailable (the store's event 4003): the next passing
    /// check answers it with 4001, as it answers the monitor's own 4000 (m4-share-silence).
    /// </summary>
    internal bool TakeOpenTimeout()
    {
        lock (_gate)
        {
            bool open = _timeoutOpen;
            _timeoutOpen = false;
            return open;
        }
    }

    /// <summary>Marks the share as not configured (files are off on this node).</summary>
    public void SetNotConfigured()
    {
        lock (_gate)
        {
            _state = FileShareState.NotConfigured;
        }
    }

    /// <summary>Records a probe's result.</summary>
    public void Record(FileShareProbeResult result, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            _last = result;
            _checkedAt = at;
            _state = result.Available ? FileShareState.Available : FileShareState.Unavailable;
            _callOutage = null;
            _latency = result.Available ? result.Elapsed : _latency;
        }
    }
}
