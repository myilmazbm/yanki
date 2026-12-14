using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Yanki.Core.Domain;
using Yanki.Core.Push;

namespace Yanki.Data.Configurations;

// M5 (m5-schema): the tables of web push (T15 b) and of the cluster's secrets, new in M5Calls. No DbSet on the context:
// access goes through the stores in Yanki.Data/Push and Yanki.Data/Secrets.

internal sealed class WebPushSubscriptionConfiguration : IEntityTypeConfiguration<WebPushSubscription>
{
    public void Configure(EntityTypeBuilder<WebPushSubscription> builder)
    {
        builder.ToTable("web_push_subscriptions");

        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.Endpoint).HasMaxLength(PushContract.MaxEndpointLength).IsUnicode(false).IsRequired()
            .UseCollation(Collations.Binary);

        // The endpoint is too long for an index key: its uniqueness is enforced on a SHA-256 of its bytes, computed by
        // SQL Server so that no writer can store a hash that does not match. The column is varchar (ASCII), so the bytes
        // hashed are the endpoint's ASCII; a lookup hashes a varchar parameter the same way (PushSql).
        builder.Property(x => x.EndpointHash)
            .HasColumnType("binary(32)")
            .HasComputedColumnSql("CONVERT(binary(32), HASHBYTES('SHA2_256', [endpoint]))", stored: true);

        builder.Property(x => x.P256dh).HasColumnType("binary(65)").HasMaxLength(PushContract.P256dhBytes).IsFixedLength().IsRequired();
        builder.Property(x => x.Auth).HasColumnType("binary(16)").HasMaxLength(PushContract.AuthSecretBytes).IsFixedLength().IsRequired();

        // One subscription per endpoint: registering an endpoint again replaces its row; the sender removes a gone one.
        builder.HasIndex(x => x.EndpointHash).IsUnique();

        // The push rule's look-up of a person's subscriptions (one seek per recipient).
        builder.HasIndex(x => x.UserId);

        // A session's subscriptions: removal at sign-out and revocation, and the cascade of the session sweeper's delete.
        builder.HasIndex(x => x.SessionId);

        // A subscription dies with its session (the sweeper's delete, a device's removal through sessions). No key to
        // users or devices: SQL Server refuses a second cascade path (users -> devices -> sessions already cascades).
        builder.HasOne<Session>()
            .WithMany()
            .HasForeignKey(x => x.SessionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ClusterSecretConfiguration : IEntityTypeConfiguration<ClusterSecret>
{
    public void Configure(EntityTypeBuilder<ClusterSecret> builder)
    {
        builder.ToTable("cluster_secrets");

        builder.HasKey(x => x.Name).IsClustered();
        builder.Property(x => x.Name).HasMaxLength(64).IsUnicode(false).UseCollation(Collations.Binary);
        builder.Property(x => x.PublicPart).HasMaxLength(256).IsUnicode(false);
        builder.Property(x => x.ProtectedValue).IsUnicode(false).IsRequired();
    }
}
