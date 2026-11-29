using FsCheck.Xunit;
using Yanki.Core.Data;
using Yanki.Protocol.V1;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>Invariants of the resume plan (docs/protocol.md "Resume (M2)", steps 2 to 4) over random Hellos and bounds.</summary>
public sealed class ResumePlanProperties
{
    [Property(MaxTest = 300)]
    public bool EveryKeyEndsInExactlyOnePlaceAndTheCapsHold(int seed, byte perConversation, ushort perHello)
    {
        var random = new Random(seed);
        int maxPerConversation = 1 + (perConversation % 60);
        int maxPerHello = maxPerConversation + (perHello % 200);
        var hello = new Hello { ProtoVersion = 1 };
        var bounds = new List<ReplayReadResult>();
        int count = random.Next(0, 30);
        for (int i = 0; i < count; i++)
        {
            Guid c = Guid.CreateVersion7();
            long lastSeq = random.Next(0, 120);
            long lastRev = random.Next(0, 40);
            bool inSince = random.Next(3) > 0;
            if (inSince)
            {
                hello.Since[c.ToString()] = random.Next(-3, (int)lastSeq + 3);
            }

            if (!inSince || random.Next(2) == 0)
            {
                hello.SinceRev[c.ToString()] = random.Next(-3, (int)lastRev + 3);
            }

            if (random.Next(5) > 0)
            {
                long visibleFrom = 1 + random.Next(0, (int)lastSeq + 2);
                bounds.Add(new ReplayReadResult(c, lastSeq, lastRev, lastSeq, lastRev, visibleFrom, 1, [], [], true, true));
            }
        }

        var request = ResumeRequest.From(hello);
        ResumePlan plan = ResumePlan.Create(request, bounds, maxPerConversation, maxPerHello);

        List<Guid> placed = [.. plan.Replays.Select(r => r.ConversationId), .. plan.Resync, .. plan.Skipped];
        bool partition = placed.Count == request.Keys.Count && placed.ToHashSet().SetEquals(request.Keys);
        bool caps = plan.Replays.All(r => r.EstimatedFrames <= maxPerConversation)
            && plan.Replays.Sum(r => r.EstimatedFrames) <= maxPerHello;
        bool ordered = plan.Replays.Zip(plan.Replays.Skip(1)).All(p =>
            p.First.EstimatedFrames < p.Second.EstimatedFrames
            || (p.First.EstimatedFrames == p.Second.EstimatedFrames
                && string.CompareOrdinal(p.First.ConversationId.ToString(), p.Second.ConversationId.ToString()) < 0));
        bool resyncSorted = plan.Resync.Select(c => c.ToString()).SequenceEqual(plan.Resync.Select(c => c.ToString()).Order(StringComparer.Ordinal));
        bool skippedAreNonMembers = plan.Skipped.All(c => bounds.TrueForAll(b => b.ConversationId != c));
        return partition && caps && ordered && resyncSorted && skippedAreNonMembers;
    }
}
