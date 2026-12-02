using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// Runs the SQL part of a resume (plan T8, docs/protocol.md "Resume (M2)"): one plan read of the bounds of
/// every requested conversation, one page read that fixes each planned conversation's upper bounds and
/// returns its rows, then the frames through the gate, flow controlled. With the default options that is
/// two replay round trips per reconnect whatever the number of conversations.
/// </summary>
/// <remarks>
/// <para>Flow control: every replay frame waits for <see cref="IReplayGate.WaitForRoomAsync"/> (the outbound
/// queue below half its capacity), so the replay never reaches the drop-everything overflow. Every SQL read of a
/// replay passes the node's catch-up admission (<see cref="CatchUpAdmission"/>, shared with <c>/sync</c> and
/// <c>/changes</c>); its slot is held for one read only, never while waiting for the queue: a client that does not
/// read cannot hold up anyone else's resume. Every read after the plan read is admitted ahead of the first reads that
/// wait. A read that waits for a slot is only delayed: it waits as long as its
/// connection lives and is never turned into <c>ResyncRequired</c>.</para>
/// <para>Caps: the plan applies <c>ReplayMaxFramesPerConversation</c> and <c>ReplayMaxFramesPerHello</c> to its
/// estimate. The page read can return more rows than estimated (messages written between the two reads);
/// a conversation whose rows would cross either cap is abandoned (<c>ResyncRequired{[C]}</c>) before any of
/// its frames is sent.</para>
/// </remarks>
internal sealed class ResumeReplayer(
    RealtimeOptions options,
    Func<IDeliveryReader> reader,
    Func<IAuthz> authz,
    Func<IConversationMembership?> memberships,
    Func<DeliveryMetrics?> resyncMetrics,
    Func<CatchUpAdmission> admission,
    InboundMetrics metrics,
    TimeProvider time,
    ILogger logger)
{
    // One line per second for the replays ended by a transient read failure (a wave can fail thousands at once).
    private readonly LogRateGate _unavailableLog = new(DataFailureLog.Interval, time);

    /// <summary>The replay of a Hello that passed the per-user replay budget; owns and disposes <paramref name="gate"/>.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A replay runs detached from the read loop; a failure must end in a defined answer to the client, never in an unobserved task.")]
    public async Task RunAsync(
        IRealtimeConnection connection,
        Guid userId,
        ResumeRequest request,
        IReplayGate gate,
        IReplayPause? pause,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        int roundTrips = 0;
        bool gateDisposed = false;
        var cursors = new List<ReplayCursor>();
        try
        {
            IReadOnlyList<ReplayReadResult> bounds;
            try
            {
                bounds = await ReadAsync(userId, [.. request.Keys.Select(c => BoundsRead(request, c))], started: false, cancellationToken);
                roundTrips++;
            }
            catch (DataUnavailableException ex)
            {
                // Membership is unknown, so no conversation may be named: one full resync releases them all.
                DataFailureLog.Unavailable(logger, _unavailableLog, "ws replay bounds", ex, "the client was told to resync");
                connection.Enqueue(ServerFrames.ResyncRequired(full: true));
                resyncMetrics()?.Resync(DeliveryMetrics.Values.Inbound);
                foreach (Guid c in request.Keys)
                {
                    gate.Complete(c, null, null);
                }

                connection.Enqueue(ServerFrames.ReplayComplete([]));
                return;
            }

            ResumePlan plan = ResumePlan.Create(request, bounds, options.ReplayMaxFramesPerConversation, options.ReplayMaxFramesPerHello);
            foreach (Guid c in plan.Skipped)
            {
                gate.Complete(c, null, null);
            }

            if (plan.Resync.Count > 0)
            {
                connection.Enqueue(ServerFrames.ResyncRequired(full: false, plan.Resync.Select(static c => c.ToString("D"))));
                resyncMetrics()?.Resync(DeliveryMetrics.Values.ReplayPlan);
                foreach (Guid c in plan.Resync)
                {
                    gate.Complete(c, null, null);
                }
            }

            if (pause is not null)
            {
                await pause.BeforeFirstReadAsync(cancellationToken);
            }

            // Conversations with nothing to replay (n = 0) come first in plan order. The plan read was their bounds
            // read: one statement, after live delivery started, so every seq or rev above its bounds reaches the gate
            // live. They complete with those bounds and cost no page read; a reconnect whose conversations are all up
            // to date (the common case in a reconnect wave) makes one replay round trip instead of two.
            int upToDate = 0;
            if (plan.Replays.Count > 0 && plan.Replays[0].EstimatedFrames == 0)
            {
                if (pause is not null)
                {
                    await pause.AfterFirstBoundsAsync(cancellationToken);
                }

                var boundsById = bounds.ToDictionary(static r => r.ConversationId);
                for (; upToDate < plan.Replays.Count && plan.Replays[upToDate].EstimatedFrames == 0; upToDate++)
                {
                    PlannedReplay planned = plan.Replays[upToDate];
                    ReplayReadResult r = boundsById[planned.ConversationId];
                    Complete(gate, planned, r.ThroughSeq, r.ThroughRev, cursors);
                }
            }

            if (upToDate < plan.Replays.Count)
            {
                IReadOnlyList<ReplayReadResult> pages;
                try
                {
                    pages = await ReadAsync(
                        userId,
                        [.. plan.Replays.Skip(upToDate).Select(p => new ReplayRead(p.ConversationId, p.AfterSeq, null, p.AfterRev, null, options.ReplayPageSize))],
                        started: true,
                        cancellationToken);
                    roundTrips++;
                }
                catch (DataUnavailableException ex)
                {
                    DataFailureLog.Unavailable(logger, _unavailableLog, "ws replay page", ex, "the replay ended at the cursors sent so far");
                    gateDisposed = true;
                    gate.Dispose();
                    connection.Enqueue(ServerFrames.ReplayComplete(cursors));
                    return;
                }

                if (pause is not null && upToDate == 0)
                {
                    await pause.AfterFirstBoundsAsync(cancellationToken);
                }

                var byId = pages.ToDictionary(static r => r.ConversationId);
                long sent = 0;
                foreach (PlannedReplay planned in plan.Replays.Skip(upToDate))
                {
                    Guid c = planned.ConversationId;
                    if (!byId.TryGetValue(c, out ReplayReadResult? page))
                    {
                        // Removed between the plan and the page read.
                        gate.Abandon(c);
                        continue;
                    }

                    (List<ChatMessageRecord> appended, List<ChatMessageRecord> changed, int reads, bool member) =
                        await CollectAsync(userId, planned, page, cancellationToken);
                    roundTrips += reads;
                    int frames = appended.Count + changed.Count;
                    if (!member || frames > options.ReplayMaxFramesPerConversation || sent + frames > options.ReplayMaxFramesPerHello)
                    {
                        gate.Abandon(c);
                        continue;
                    }

                    ConversationOutcome outcome = await StreamAsync(gate, c, appended, changed, cancellationToken);
                    if (outcome == ConversationOutcome.Closing)
                    {
                        return;
                    }

                    sent += frames;
                    metrics.ReplayFrames("message_appended", appended.Count);
                    metrics.ReplayFrames("message_changed", changed.Count);
                    if (outcome == ConversationOutcome.Streamed)
                    {
                        Complete(gate, planned, page.ThroughSeq, page.ThroughRev, cursors);
                    }
                }
            }

            if (!await gate.WaitForRoomAsync(cancellationToken))
            {
                return;
            }

            connection.Enqueue(ServerFrames.ReplayComplete(cursors));
            metrics.ReplayFinished(Stopwatch.GetElapsedTime(started), roundTrips);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || admission().IsStopping)
        {
            // The connection closed, or the node stopped the admission while a read waited (its connection is closing
            // too); the gate drops what it holds.
        }
        catch (Exception ex)
        {
            InboundLog.ReplayFailed(logger, connection.ConnectionId, ex);
            if (!gateDisposed)
            {
                gateDisposed = true;
                gate.Dispose();
            }

            connection.Enqueue(ServerFrames.ReplayComplete(cursors));
        }
        finally
        {
            if (!gateDisposed)
            {
                gate.Dispose();
            }
        }
    }

    /// <summary>
    /// The per-user replay budget was empty (docs/protocol.md "Kullanıcı başına oynatma bütçesi"): nothing is
    /// replayed and no gate was closed. The cached conversation authorization (<see cref="IAuthz"/>, plan T4)
    /// decides which conversations are the caller's, so a client that keeps reconnecting past its budget runs
    /// no replay read. A check whose member list is cached (<see cref="IConversationMembership.TryGetCached"/>) reads
    /// nothing and passes no admission; each other check loads one member list from SQL and passes the catch-up
    /// admission as one read, its slot held for that load only. They get one <c>ResyncRequired</c> (keys are already in
    /// canonical string order), then the empty <c>ReplayComplete</c>.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A replay runs detached from the read loop; a failure must end in a defined answer to the client, never in an unobserved task.")]
    public async Task RunOverBudgetAsync(IRealtimeConnection connection, SessionPrincipal principal, ResumeRequest request, CancellationToken cancellationToken)
    {
        try
        {
            IAuthz decide = authz();
            IConversationMembership? cached = memberships();
            var listed = new List<string>(request.Keys.Count);
            bool started = false;
            foreach (Guid c in request.Keys)
            {
                bool allowed;
                if (cached?.TryGetCached(c) is not null)
                {
                    // A cache hit: no SQL, so no admission (it would only wait behind the wave for nothing).
                    allowed = await decide.IsAllowedAsync(principal, ConversationAction.Read, c, cancellationToken);
                }
                else
                {
                    // The first load waits with the first reads; every later one is a started replay's (it goes first).
                    using (await admission().EnterResumeAsync(started, cancellationToken))
                    {
                        allowed = await decide.IsAllowedAsync(principal, ConversationAction.Read, c, cancellationToken);
                    }

                    started = true;
                }

                if (allowed)
                {
                    listed.Add(c.ToString("D"));
                }
            }

            if (listed.Count > 0)
            {
                connection.Enqueue(ServerFrames.ResyncRequired(full: false, listed));
                resyncMetrics()?.Resync(DeliveryMetrics.Values.ReplayBudget);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || admission().IsStopping)
        {
            return;
        }
        catch (DataUnavailableException ex)
        {
            DataFailureLog.Unavailable(logger, _unavailableLog, "ws replay over budget", ex, "the client was told to resync");
            connection.Enqueue(ServerFrames.ResyncRequired(full: true));
            resyncMetrics()?.Resync(DeliveryMetrics.Values.ReplayBudget);
        }
        catch (Exception ex)
        {
            InboundLog.ReplayReadFailed(logger, connection.ConnectionId, ex);
            connection.Enqueue(ServerFrames.ResyncRequired(full: true));
            resyncMetrics()?.Resync(DeliveryMetrics.Values.ReplayBudget);
        }

        connection.Enqueue(ServerFrames.ReplayComplete([]));
    }

    /// <summary>Ends the replay of <paramref name="planned"/> at the bounds it was read with and records its cursor.</summary>
    private static void Complete(IReplayGate gate, PlannedReplay planned, long throughSeq, long throughRev, List<ReplayCursor> cursors)
    {
        long? seq = planned.AfterSeq is null ? null : throughSeq;
        long? rev = planned.AfterRev is null ? null : throughRev;
        if (!gate.Complete(planned.ConversationId, seq, rev))
        {
            return;
        }

        var cursor = new ReplayCursor { ConversationId = planned.ConversationId.ToString("D") };
        if (seq is { } s)
        {
            cursor.ThroughSeq = s;
        }

        if (rev is { } r)
        {
            cursor.ThroughRev = r;
        }

        cursors.Add(cursor);
    }

    private static ReplayRead BoundsRead(ResumeRequest request, Guid c) =>
        new(
            c,
            request.Since.TryGetValue(c, out long s) ? s : null,
            null,
            request.SinceRev.TryGetValue(c, out long r) ? r : null,
            null,
            Limit: 0);

    /// <summary>The rows of one planned conversation; further pages only when a stream did not fit the first one.</summary>
    private async Task<(List<ChatMessageRecord> Appended, List<ChatMessageRecord> Changed, int Reads, bool Member)> CollectAsync(
        Guid userId,
        PlannedReplay planned,
        ReplayReadResult page,
        CancellationToken cancellationToken)
    {
        var appended = new List<ChatMessageRecord>(page.Appended);
        var changed = new List<ChatMessageRecord>(page.Changed);
        bool appendedDone = planned.AfterSeq is null || page.AppendedComplete;
        bool changedDone = planned.AfterRev is null || page.ChangedComplete;
        int reads = 0;

        while ((!appendedDone || !changedDone) && appended.Count + changed.Count <= options.ReplayMaxFramesPerConversation)
        {
            var next = new ReplayRead(
                planned.ConversationId,
                appendedDone ? null : appended.Count > 0 ? appended[^1].Seq : planned.AfterSeq,
                appendedDone ? null : page.ThroughSeq,
                changedDone ? null : changed.Count > 0 ? changed[^1].Rev : planned.AfterRev,
                changedDone ? null : page.ThroughRev,
                options.ReplayPageSize);
            IReadOnlyList<ReplayReadResult> more = await ReadAsync(userId, [next], started: true, cancellationToken);
            reads++;
            if (more.Count == 0)
            {
                return (appended, changed, reads, false);
            }

            ReplayReadResult result = more[0];
            if (!appendedDone)
            {
                appended.AddRange(result.Appended);
                appendedDone = result.AppendedComplete;
            }

            if (!changedDone)
            {
                changed.AddRange(result.Changed);
                changedDone = result.ChangedComplete;
            }
        }

        return (appended, changed, reads, true);
    }

    private static async ValueTask<ConversationOutcome> StreamAsync(
        IReplayGate gate,
        Guid conversationId,
        List<ChatMessageRecord> appended,
        List<ChatMessageRecord> changed,
        CancellationToken cancellationToken)
    {
        foreach (ChatMessageRecord message in appended)
        {
            if (!await gate.WaitForRoomAsync(cancellationToken))
            {
                return ConversationOutcome.Closing;
            }

            if (!gate.TryEnqueueReplay(conversationId, ChatFrames.MessageAppended(message, DeliveryPath.Replay)))
            {
                return ConversationOutcome.Lost;
            }
        }

        foreach (ChatMessageRecord message in changed)
        {
            if (!await gate.WaitForRoomAsync(cancellationToken))
            {
                return ConversationOutcome.Closing;
            }

            if (!gate.TryEnqueueReplay(conversationId, ChatFrames.MessageChanged(message, DeliveryPath.Replay)))
            {
                return ConversationOutcome.Lost;
            }
        }

        return ConversationOutcome.Streamed;
    }

    // started: false for the plan read; true for the page and continuation reads, which are admitted before the first
    // reads that wait (the replay's gates are closed and its live events pile up meanwhile).
    private async Task<IReadOnlyList<ReplayReadResult>> ReadAsync(Guid userId, IReadOnlyList<ReplayRead> reads, bool started, CancellationToken cancellationToken)
    {
        // A resume read always gets a slot (it is never refused, only delayed); the slot goes back when the read ends,
        // also when it failed or was cancelled.
        using (await admission().EnterResumeAsync(started, cancellationToken))
        {
            return await reader().ReadReplayAsync(userId, reads, cancellationToken);
        }
    }

    private enum ConversationOutcome
    {
        Streamed,
        Lost,
        Closing,
    }
}
