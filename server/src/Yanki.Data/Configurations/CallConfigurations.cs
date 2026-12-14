using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Data.Modeling;

namespace Yanki.Data.Configurations;

// M5 (m5-schema): the call schema of the plan's one migration (M5Calls). The tables come from the first migration and
// were never written before M5; M5 adds nullable columns without defaults (docs/data-model.md "Göç kuralları") and the
// indexes below, each named after the query it serves (docs/data-model.md "Aramalar (M5)"). No foreign key (the history
// tables' rule). The live-call filter everywhere is "state < 2" (ringing or active).

internal sealed class CallConfiguration : IEntityTypeConfiguration<Call>
{
    public void Configure(EntityTypeBuilder<Call> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.RoomName).HasMaxLength(128).IsRequired();
        builder.Property(x => x.EndReason).HasMaxLength(64);
        builder.Property(x => x.RecordingKey).HasMaxLength(400);

        builder.Property(x => x.MediaNode).HasMaxLength(CallContract.MaxMediaNodeNameLength).IsUnicode(false).UseCollation(Collations.Binary);
        builder.Property(x => x.MediaRoomId).HasMaxLength(CallContract.MaxLiveKitIdLength).IsUnicode(false).UseCollation(Collations.Binary);
        builder.Property(x => x.LinkSecret).HasColumnType(CallSchema.LinkSecretType).HasMaxLength(CallContract.LinkSecretBytes).IsFixedLength();
        builder.Property(x => x.Title).HasMaxLength(CallBounds.TitleMaxUnits);
        builder.Property(x => x.CardMessageId).IsMessageId();

        // The media server addresses a call by room name.
        builder.HasIndex(x => x.RoomName).IsUnique();

        // Call history inside a conversation, newest first.
        builder.HasIndex(x => new { x.ConversationId, x.StartedAt }).HasFilter("[conversation_id] IS NOT NULL");

        // First migration: the live calls. M5: every live call at once (the mesh repair's one read, T1 d; the
        // reconciliation's calls that no node listing covers, T4).
        builder.HasIndex(x => x.State).HasFilter("[state] < 2");

        // T3: one live call per conversation, enforced here. A second start loses on this index whatever the order of
        // statements (error 2601, CallSchema.IsLiveConversationConflict); a link meeting (no conversation) is outside the
        // filter. Also the second half of "my ringing and live calls" (T1 a, T11): the live call of each conversation
        // the person is a member of, one seek per membership or one scan of the live calls, without a key lookup.
        builder.HasIndex(x => x.ConversationId, CallSchema.LiveConversationIndex)
            .IsUnique()
            .HasFilter("[conversation_id] IS NOT NULL AND [state] < 2")
            .IncludeProperties(x => new { x.Kind, x.State, x.Version, x.StartedBy, x.StartedAt, x.RingDeadline, x.Webinar });

        // An idempotent start (and link meeting creation): the starter's request id names one call.
        builder.HasIndex(x => new { x.StartedBy, x.StartRequestId }, CallSchema.StartRequestIndex)
            .IsUnique()
            .HasFilter("[start_request_id] IS NOT NULL");

        // T4 (D1: ringing is each person's own): the calls with a ringing row, by deadline: the ring-deadline job's scan
        // ("past the deadline"), the re-announce's list, and the recovery of a lost or orphaned ring-deadline job. A call
        // keeps ring_deadline exactly while one of its rows rings (CallDecision.RingDeadline: the write that leaves no row
        // ringing clears it), so a ringing call and an active group call whose other members still ring are found alike,
        // and an answered call leaves the index as soon as its last ring ends.
        builder.HasIndex(x => x.RingDeadline, "IX_calls_ringing")
            .HasFilter("[state] < 2 AND [ring_deadline] IS NOT NULL")
            .IncludeProperties(x => x.Version);

        // T4, T6: the live calls of a media node: the reconciliation's list per node, and the node loads for placement
        // (seated participants are then counted on call_participants' key).
        builder.HasIndex(x => x.MediaNode, "IX_calls_live_node")
            .HasFilter("[state] < 2 AND [media_node] IS NOT NULL")
            .IncludeProperties(x => new { x.MediaRoomId, x.Version });

        // T10: ended calls of a conversation whose card is not written yet, oldest first: how a card job lost with a node
        // is found again. Holds only the backlog (a written card leaves the index).
        builder.HasIndex(x => x.EndedAt, "IX_calls_uncarded")
            .HasFilter("[state] = 2 AND [card_message_id] IS NULL AND [conversation_id] IS NOT NULL");
    }
}

internal sealed class CallParticipantConfiguration : IEntityTypeConfiguration<CallParticipant>
{
    public void Configure(EntityTypeBuilder<CallParticipant> builder)
    {
        // A participant by call and person, and every participant of a call (the reconciliation, the removed list,
        // the participant count): the clustered key.
        builder.HasKey(x => new { x.CallId, x.UserId }).IsClustered();
        builder.Property(x => x.CallId).ValueGeneratedNever();
        builder.Property(x => x.UserId).ValueGeneratedNever();

        builder.Property(x => x.MediaSessionId).HasMaxLength(CallContract.MaxLiveKitIdLength).IsUnicode(false).UseCollation(Collations.Binary);

        // "my call history".
        builder.HasIndex(x => new { x.UserId, x.InvitedAt });

        // T1 (a): the first half of "my ringing and live calls": the person's rows that ring or hold a seat. Every end
        // of a call turns its ringing rows missed and its seated rows left (CallStateMachine), so the index holds the
        // live rows only.
        builder.HasIndex(x => x.UserId, "IX_call_participants_live_user")
            .HasFilter("[state] IN (1, 2)")
            .IncludeProperties(x => new { x.State, x.Role, x.SeatRequestId });
    }
}

/// <summary>M5 (m5-schema): names of the call schema that code outside the configuration needs.</summary>
public static class CallSchema
{
    /// <summary>The filtered unique index that allows one live call per conversation (T3).</summary>
    public const string LiveConversationIndex = "UX_calls_live_conversation";

    /// <summary>The filtered unique index of the start's request id per starter.</summary>
    public const string StartRequestIndex = "UX_calls_start_request";

    /// <summary>The SQL type of a link meeting's secret.</summary>
    public const string LinkSecretType = "binary(32)";

    /// <summary>
    /// True when <paramref name="exception"/> is the loss of a start on <see cref="LiveConversationIndex"/>: the
    /// conversation already has a live call (T3). Any other failure, a duplicate on another index included, is false.
    /// </summary>
    public static bool IsLiveConversationConflict(Microsoft.Data.SqlClient.SqlException exception) =>
        IsDuplicateOn(exception, LiveConversationIndex);

    /// <summary>True when <paramref name="exception"/> is a repeated start request (<see cref="StartRequestIndex"/>).</summary>
    public static bool IsRepeatedStart(Microsoft.Data.SqlClient.SqlException exception) =>
        IsDuplicateOn(exception, StartRequestIndex);

    // 2601: "Cannot insert duplicate key row in object ... with unique index '<name>'"; the index name is the one
    // stable part of the text in every language of the server.
    private static bool IsDuplicateOn(Microsoft.Data.SqlClient.SqlException exception, string index)
    {
        ArgumentNullException.ThrowIfNull(exception);
        foreach (Microsoft.Data.SqlClient.SqlError error in exception.Errors)
        {
            if (error.Number == 2601 && error.Message.Contains($"'{index}'", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
