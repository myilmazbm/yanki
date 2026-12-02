using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Realtime.Configuration;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// The M2 option keys are a frozen contract between packages and with docs/protocol.md: a changed default
/// silently changes a protocol limit (K10's body limit, the 30 s leak window, the replay caps).
/// </summary>
public sealed class M2OptionsTests
{
    [Fact]
    public void Chat_defaults_match_the_protocol()
    {
        var options = new ChatOptions();

        Assert.Equal(4_000, options.MaxBodyLength);
        Assert.Equal(4_096, options.MaxMetadataBytes);
        Assert.Equal(250, options.MaxGroupMembers);
        Assert.Equal(200, options.MaxGroupTitleLength);
        Assert.Equal(100, options.LargeConversationMembers);
        Assert.Equal(250_000, options.LargeConversationDeliveriesPerSecond);
        Assert.Equal(10, options.ConversationCreatesPerMinute);
        Assert.Equal(60, options.MemberAddsPerMinute);
        Assert.True(options.AllowDeleteOwnMessage);
        Assert.Equal(AddedMemberHistory.AdderChooses, options.AddedMemberHistory);
        Assert.Equal(50, options.HistoryDefaultLimit);
        Assert.Equal(100, options.ChangesDefaultLimit);
        Assert.Empty(Validate(options));
    }

    [Fact]
    public void The_body_limit_cannot_exceed_the_storage_column() =>
        Assert.NotEmpty(Validate(new ChatOptions { MaxBodyLength = 4_001 }));

    [Fact]
    public void Realtime_M2_defaults_match_the_protocol()
    {
        var options = new RealtimeOptions();

        Assert.Equal(8, options.RequestQueueCapacity);
        Assert.Equal(10, options.UserSendPerSecond);
        Assert.Equal(30, options.UserSendBurst);
        Assert.Equal(5, options.MaxFocus);
        Assert.Equal(200, options.MaxPresenceSubscriptions);
        Assert.Equal(1_000, options.MaxPresenceSubscriptionsPerUser);
        Assert.Equal(30_000, options.MemberCacheLifetimeMs);
        Assert.Equal(60_000, options.FocusRevalidateIntervalMs);
        Assert.Equal(50, options.MaxResumeConversations);
        Assert.Equal(500, options.ReplayMaxFramesPerConversation);
        Assert.Equal(2_000, options.ReplayMaxFramesPerHello);
        Assert.Equal(500, options.ReplayPageSize);
        Assert.Equal(16, options.CatchUpMaxConcurrentReads);
        Assert.Equal(10_000, options.CatchUpMaxQueuedReads);
        Assert.Equal(10, options.ReplayHellosPerMinute);
        Assert.Equal(50, options.SequencerGapFillDelayMs);
        Assert.Equal(128, options.ReplayQueueThreshold);
    }

    [Fact]
    public void The_member_cache_lifetime_cannot_exceed_the_documented_leak_window() =>
        Assert.NotEmpty(Validate(new RealtimeOptions { MemberCacheLifetimeMs = 30_001 }));

    [Fact]
    public void Cluster_defaults_validate_and_describe_a_single_node()
    {
        ClusterOptions options = Bind([]);

        Assert.False(options.Enabled);
        Assert.Equal(ClusterOptions.DefaultMeshPort, options.MeshPort);
        Assert.Equal("yanki", options.ClusterId);
        Assert.Equal(10_000, options.CatchUpMarginMs);
        Assert.True(new ValidateClusterOptions().Validate(null, options).Succeeded);
    }

    [Fact]
    public void An_enabled_mesh_needs_an_allow_list_and_a_real_certificate()
    {
        ValidateOptionsResult result = new ValidateClusterOptions().Validate(null, new ClusterOptions { Enabled = true });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("AllowedPeer", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("Certificate", StringComparison.Ordinal));
    }

    [Fact]
    public void An_enabled_mesh_with_allow_list_and_store_certificate_validates()
    {
        ClusterOptions options = Bind(new Dictionary<string, string?>
        {
            ["Yanki:Cluster:Enabled"] = "true",
            ["Yanki:Cluster:Certificate:Source"] = "Store",
            ["Yanki:Cluster:Certificate:Thumbprint"] = new string('A', 40),
            ["Yanki:Cluster:AllowedPeerThumbprints:0"] = new string('b', 40),
        });

        Assert.True(new ValidateClusterOptions().Validate(null, options).Succeeded);
    }

    [Fact]
    public void The_catch_up_margin_must_exceed_the_tolerated_skew()
    {
        ValidateOptionsResult result = new ValidateClusterOptions().Validate(null, new ClusterOptions { CatchUpMarginMs = 500, MaxClockSkewMs = 500 });

        Assert.True(result.Failed);
    }

    [Fact]
    public void Option_registration_is_idempotent()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddYankiChatOptions(configuration).AddYankiChatOptions(configuration);
        services.AddYankiClusterOptions(configuration).AddYankiClusterOptions(configuration);

        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<ClusterOptions>));
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Equal(4_000, provider.GetRequiredService<IOptions<ChatOptions>>().Value.MaxBodyLength);
    }

    private static ClusterOptions Bind(Dictionary<string, string?> values)
    {
        var options = new ClusterOptions();
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection(ClusterOptions.SectionName).Bind(options);
        return options;
    }

    private static List<ValidationResult> Validate(object options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }
}
