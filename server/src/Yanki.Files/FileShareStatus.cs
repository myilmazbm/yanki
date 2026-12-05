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
    public void ReportUnavailable()
    {
        lock (_gate)
        {
            if (_state != FileShareState.NotConfigured)
            {
                _state = FileShareState.Unavailable;
            }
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
            _latency = result.Available ? result.Elapsed : _latency;
        }
    }
}
