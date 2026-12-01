using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Yanki.Core.Domain;

namespace Yanki.Data.Configurations;

internal sealed class TeamConfiguration : IEntityTypeConfiguration<Team>
{
    public void Configure(EntityTypeBuilder<Team> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.HomeDomain).HasMaxLength(255).IsRequired();
        // The slug carries nothing of the creator: the team's id until federation gives it a meaning (P20 au).
        builder.Property(x => x.Slug).HasMaxLength(64).IsRequired();
        // TeamsOptions.MaxNameLength counts code points (100), so up to 200 UTF-16 units.
        builder.Property(x => x.Name).HasMaxLength(256).IsRequired();
        // The protocol's 1,000 code points are up to 2,000 UTF-16 units (P20 at; widened from 1,024 by M3TextLengths).
        builder.Property(x => x.Description).HasMaxLength(2000);

        builder.HasIndex(x => new { x.HomeDomain, x.Slug }).IsUnique();

        // The general channel (K4 (b)). Restrict: the channel cannot be deleted while it is the team's general one.
        // (conversations.team_id points the other way; SQL Server accepts the cycle because neither side cascades.)
        builder.HasOne<Conversation>()
            .WithMany()
            .HasForeignKey(x => x.GeneralConversationId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.GeneralConversationId)
            .IsUnique()
            .HasFilter("[general_conversation_id] IS NOT NULL");
    }
}

internal sealed class TeamMemberConfiguration : IEntityTypeConfiguration<TeamMember>
{
    public void Configure(EntityTypeBuilder<TeamMember> builder)
    {
        builder.HasKey(x => new { x.TeamId, x.UserId }).IsClustered();
        builder.Property(x => x.TeamId).ValueGeneratedNever();
        builder.Property(x => x.UserId).ValueGeneratedNever();

        // "which teams am I in" is the only other access path.
        builder.HasIndex(x => x.UserId);

        builder.HasOne<Team>()
            .WithMany()
            .HasForeignKey(x => x.TeamId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
