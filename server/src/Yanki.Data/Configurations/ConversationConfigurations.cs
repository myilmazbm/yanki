using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Yanki.Core.Domain;

namespace Yanki.Data.Configurations;

internal sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.HomeDomain).HasMaxLength(255).IsRequired();
        builder.Property(x => x.Slug).HasMaxLength(64);
        // ChatOptions.MaxGroupTitleLength counts code points (at most 1,000), so up to 2,000 UTF-16 units.
        builder.Property(x => x.Title).HasMaxLength(2000);
        // The protocol's 1,000 code points are up to 2,000 UTF-16 units (P20 at; widened from 1,024 by M3TextLengths).
        builder.Property(x => x.Topic).HasMaxLength(2000);

        builder.HasIndex(x => new { x.TeamId, x.Slug })
            .IsUnique()
            .HasFilter("[team_id] IS NOT NULL AND [slug] IS NOT NULL");

        builder.HasIndex(x => x.TeamId).HasFilter("[team_id] IS NOT NULL");

        // Group creation is idempotent per (creator, request id) (plan T10); the key lives as long as the group.
        builder.HasIndex(x => new { x.CreatedBy, x.CreateRequestId })
            .IsUnique()
            .HasFilter("[create_request_id] IS NOT NULL");

        builder.HasOne<Team>()
            .WithMany()
            .HasForeignKey(x => x.TeamId)
            .OnDelete(DeleteBehavior.Restrict);

        // M3 columns (visibility, last_everyone_mention_seq, member_count; T4, T6, P9) are nullable with no default and
        // no constraint, so adding them rewrites no row and validates nothing (T16). Existing rows keep NULL: a channel
        // visibility is written at channel creation, the member count by the first write that needs it.

        builder.ToTable(t =>
        {
            t.HasCheckConstraint("ck_conversations_last_seq", "[last_seq] >= 0");
            t.HasCheckConstraint("ck_conversations_counters", "[last_rev] >= 0 AND [members_rev] >= 0");
        });
    }
}

internal sealed class DmPairConfiguration : IEntityTypeConfiguration<DmPair>
{
    public void Configure(EntityTypeBuilder<DmPair> builder)
    {
        builder.HasKey(x => x.ConversationId).IsClustered();
        builder.Property(x => x.ConversationId).ValueGeneratedNever();

        // The point of the table: at most one DM conversation per unordered pair.
        builder.HasIndex(x => new { x.UserA, x.UserB }).IsUnique();

        builder.HasOne<Conversation>()
            .WithMany()
            .HasForeignKey(x => x.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);

        // Enforces the canonical order that makes the unique index meaningful. Compared with SQL
        // Server's uniqueidentifier collation, which is what DmPair.Order() reproduces in C#.
        builder.ToTable(t => t.HasCheckConstraint("ck_dm_pairs_order", "[user_a] < [user_b]"));
    }
}

internal sealed class ConversationMemberConfiguration : IEntityTypeConfiguration<ConversationMember>
{
    public void Configure(EntityTypeBuilder<ConversationMember> builder)
    {
        builder.HasKey(x => new { x.ConversationId, x.UserId }).IsClustered();
        builder.Property(x => x.ConversationId).ValueGeneratedNever();
        builder.Property(x => x.UserId).ValueGeneratedNever();

        // "my conversation list" (GET /api/v1/sync): seek by user, then read the member columns straight from the
        // index; role, the visibility frontier and (M4) the join time are included so a user with thousands of
        // memberships costs no key lookup per row.
        builder.HasIndex(x => x.UserId)
            .IncludeProperties(x => new { x.LastReadSeq, x.MentionCount, x.Muted, x.NotifyLevel, x.Role, x.VisibleFromSeq, x.JoinedAt });

        builder.HasOne<Conversation>()
            .WithMany()
            .HasForeignKey(x => x.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.ToTable(t => t.HasCheckConstraint(
            "ck_conversation_members_counters",
            "[last_read_seq] >= 0 AND [mention_count] >= 0 AND [visible_from_seq] >= 1"));
    }
}
