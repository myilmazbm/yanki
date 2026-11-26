using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Yanki.Core.Domain;

namespace Yanki.Data.Configurations;

internal sealed class IdentitySourceConfiguration : IEntityTypeConfiguration<IdentitySource>
{
    public void Configure(EntityTypeBuilder<IdentitySource> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.Name).HasMaxLength(128).IsRequired();
        builder.Property(x => x.HomeDomain).HasMaxLength(255).IsRequired();
        builder.Property(x => x.Config);

        builder.HasIndex(x => x.Name).IsUnique();

        builder.ToTable(t => t.HasCheckConstraint(
            "ck_identity_sources_config_json",
            "[config] IS NULL OR ISJSON([config]) = 1"));
    }
}

internal sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.ExternalId).HasMaxLength(256);
        builder.Property(x => x.HomeDomain).HasMaxLength(255).IsRequired();
        builder.Property(x => x.UserName).HasMaxLength(128).IsRequired();
        builder.Property(x => x.DisplayName).HasMaxLength(256).IsRequired();
        builder.Property(x => x.Email).HasMaxLength(320);
        builder.Property(x => x.AvatarKey).HasMaxLength(256);
        builder.Property(x => x.JobTitle).HasColumnName("title").HasMaxLength(128);
        builder.Property(x => x.Department).HasMaxLength(128);

        // String form of a SID: "S-1-" plus at most 15 sub-authorities of up to 10 digits each.
        builder.Property(x => x.Sid).HasMaxLength(184);

        // AD allows up to 1024 characters; not indexed, sign-in looks users up by user_name (K8).
        builder.Property(x => x.Upn).HasMaxLength(1024);

        // Login name is unique inside a federation domain, not globally.
        builder.HasIndex(x => new { x.HomeDomain, x.UserName }).IsUnique();

        // One row per directory object, when the user comes from a directory.
        builder.HasIndex(x => new { x.IdentitySourceId, x.ExternalId })
            .IsUnique()
            .HasFilter("[external_id] IS NOT NULL");

        builder.HasIndex(x => x.Email).HasFilter("[email] IS NOT NULL");

        // Negotiate resolves the signed-in user by SID; a SID identifies exactly one user across
        // every source (forests do not share domain SIDs).
        builder.HasIndex(x => x.Sid)
            .IsUnique()
            .HasFilter("[sid] IS NOT NULL");

        builder.HasOne<IdentitySource>()
            .WithMany()
            .HasForeignKey(x => x.IdentitySourceId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DeviceConfiguration : IEntityTypeConfiguration<Device>
{
    public void Configure(EntityTypeBuilder<Device> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.Name).HasMaxLength(128).IsRequired();
        builder.Property(x => x.PushToken).HasMaxLength(512);
        builder.Property(x => x.AppVersion).HasMaxLength(64);

        builder.HasIndex(x => x.UserId);

        // A push token must never be registered on two devices, or the fan-out would double deliver.
        builder.HasIndex(x => x.PushToken).IsUnique().HasFilter("[push_token] IS NOT NULL");

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SessionConfiguration : IEntityTypeConfiguration<Session>
{
    public void Configure(EntityTypeBuilder<Session> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.TokenHash).HasMaxLength(88).IsRequired();
        builder.Property(x => x.IpAddress).HasMaxLength(45);
        builder.Property(x => x.UserAgent).HasMaxLength(512);

        // Authentication looks the session up by token hash only.
        builder.HasIndex(x => x.TokenHash).IsUnique();
        builder.HasIndex(x => x.UserId);

        // Retention: expired sessions are swept along this index.
        builder.HasIndex(x => x.ExpiresAt);

        // Revocation poll (K4): every node reads "revoked since my last poll" a few times a second.
        // Filtered, so the index holds revoked rows only and the poll is a short range seek.
        builder.HasIndex(x => x.RevokedAt).HasFilter("[revoked_at] IS NOT NULL");

        // NO ACTION, not CASCADE: a user is normally soft deleted (UserState.Deleted) and a hard
        // delete has to purge sessions explicitly. It also keeps the delete graph acyclic, since
        // users -> devices -> sessions already cascades.
        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        // Removing a device signs its sessions out.
        builder.HasOne<Device>()
            .WithMany()
            .HasForeignKey(x => x.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SignInHandoffConfiguration : IEntityTypeConfiguration<SignInHandoff>
{
    public void Configure(EntityTypeBuilder<SignInHandoff> builder)
    {
        // No DbSet on YankiDbContext (the table belongs to the identity module), so the plural
        // table name is spelled out; access goes through Set<SignInHandoff>() or raw SQL.
        builder.ToTable("sign_in_handoffs");

        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.CodeHash).HasMaxLength(88).IsRequired();
        builder.Property(x => x.ClientBinding).HasMaxLength(128).IsRequired();

        // Redemption is a single seek on the hash.
        builder.HasIndex(x => x.CodeHash).IsUnique();

        // Purge of expired codes.
        builder.HasIndex(x => x.ExpiresAt);

        // A hand-over dies with its user; it is seconds old and carries nothing worth keeping.
        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DataProtectionKeyConfiguration : IEntityTypeConfiguration<DataProtectionKey>
{
    public void Configure(EntityTypeBuilder<DataProtectionKey> builder)
    {
        builder.ToTable("data_protection_keys");

        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.FriendlyName).HasMaxLength(256);
        builder.Property(x => x.Xml).IsRequired();
    }
}
