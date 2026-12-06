using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Files;

namespace Yanki.TestNode;

/// <summary>
/// For M4's line-8 measurement (the lead's decision 3 of 2026-12-06: a failed run names the share): every change of the
/// node's own file share status, the object its file endpoints ask before they answer 503 (<see cref="IFileShareStatus"/>,
/// kept by the share probe and by every store call that finds the share gone). The product has no meter of it, and its
/// log events 4000/4001 come only from the probe's own changes (a store call's report is not logged), so the status
/// itself is read every <see cref="Poll"/> from inside the node. Written into the files dump with the node's other
/// files numbers; the cluster driver cuts the intervals by the run's windows.
/// </summary>
internal sealed class ShareStatusRecorder
{
    /// <summary>How often the status is read (an outage shorter than this can be missed; the probe runs every 10 s).</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);

    private readonly Lock _gate = new();
    private readonly List<(DateTimeOffset At, bool Available, FileShareState State)> _changes = [];

    /// <summary>Adds the reader to the host (it starts and stops with the node).</summary>
    public void Register(IServiceCollection services) =>
        services.AddHostedService(sp => new Reader(this, sp.GetService<IFileShareStatus>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));

    /// <summary>Writes <c>shareStatus</c>: the reading period and every change (UTC, available, state).</summary>
    public void Write(Utf8JsonWriter json)
    {
        lock (_gate)
        {
            json.WriteStartObject("shareStatus");
            json.WriteNumber("pollMs", Poll.TotalMilliseconds);
            json.WriteBoolean("read", _changes.Count > 0);
            json.WriteString("columns", "utc, available, state");
            json.WriteStartArray("changes");
            foreach ((DateTimeOffset at, bool available, FileShareState state) in _changes)
            {
                json.WriteStartArray();
                json.WriteStringValue(at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                json.WriteBooleanValue(available);
                json.WriteStringValue(state.ToString());
                json.WriteEndArray();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }
    }

    private void Note(DateTimeOffset at, FileShareState state, bool available)
    {
        lock (_gate)
        {
            if (_changes.Count == 0 || _changes[^1].State != state)
            {
                _changes.Add((at, available, state));
            }
        }
    }

    private sealed class Reader(ShareStatusRecorder owner, IFileShareStatus? status, TimeProvider time) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (status is null)
            {
                return;
            }

            using var timer = new PeriodicTimer(Poll, time);
            try
            {
                do
                {
                    // Read once; available as IFileShareStatus.IsAvailable defines it.
                    FileShareState state = status.State;
                    owner.Note(time.GetUtcNow(), state, state is FileShareState.Available or FileShareState.Unknown);
                }
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The node is stopping.
            }
        }
    }
}
