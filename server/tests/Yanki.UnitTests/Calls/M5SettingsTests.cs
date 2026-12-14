using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Push;

namespace Yanki.UnitTests.Calls;

/// <summary>
/// M5 (m5-schema, m5-wave0-unify): <c>Yanki:Media</c> and <c>Yanki:Push</c> refuse what they must (the contract's node names, unique;
/// well-formed addresses; push off needs nothing, on needs its list and its relay; allow-list entries are whole-label host
/// suffixes), the call settings' bounds are the contract's, and the allow-list matches whole labels only.
/// </summary>
public sealed class M5SettingsTests
{
    [Fact]
    public void The_defaults_are_valid_and_push_is_off()
    {
        (MediaOptions media, PushOptions push) = Bind([]);
        Assert.Empty(media.Nodes);
        Assert.False(push.Enabled);
        Assert.False(push.DirectSend);
    }

    /// <summary>
    /// One place for a bound: what a client is announced (<c>ringSeconds</c>, <c>ringMaxMembers</c>,
    /// <c>maxCallParticipants</c>) and the two call buckets take their defaults and allowed ranges from
    /// <see cref="CallContract"/>; a setting cannot allow a value the protocol declares out of range.
    /// </summary>
    [Fact]
    public void The_call_settings_take_their_defaults_and_ranges_from_the_contract()
    {
        var media = new MediaOptions();
        Assert.Equal(
            (CallContract.DefaultRingSeconds, CallContract.DefaultRingMaxMembers, CallContract.DefaultMaxParticipants),
            (media.RingSeconds, media.RingLimit, media.ParticipantLimit));
        Assert.Equal(
            (CallContract.DefaultStartsPerMinute, CallContract.DefaultStartBurst, CallContract.DefaultCallRequestsPerSecond, CallContract.DefaultCallRequestBurst),
            (media.CallStartsPerMinute, media.CallStartBurst, media.CallRequestsPerSecond, media.CallRequestBurst));

        Assert.Equal((CallContract.MinRingSeconds, CallContract.MaxRingSeconds), RangeOf(nameof(MediaOptions.RingSeconds)));
        Assert.Equal((CallContract.MinRingMaxMembers, CallContract.MaxRingMaxMembers), RangeOf(nameof(MediaOptions.RingLimit)));
        Assert.Equal((CallContract.MinMaxParticipants, CallContract.MaxMaxParticipants), RangeOf(nameof(MediaOptions.ParticipantLimit)));
    }

    [Theory]
    [InlineData("Yanki:Media:Nodes:0:Name", "Media-01", "Name must be")]
    [InlineData("Yanki:Media:Nodes:0:Name", "media.01", "Name must be")]
    [InlineData("Yanki:Media:Nodes:0:Name", "a23456789012345678901234567890123", "Name must be")]
    [InlineData("Yanki:Media:Nodes:0:Url", "ws://media-01.corp.example:7880", "Url must be")]
    [InlineData("Yanki:Media:Nodes:0:Url", "http://user:pw@media-01.corp.example:7880", "Url must be")]
    [InlineData("Yanki:Media:Nodes:0:Url", "media-01.corp.example:7880", "Url must be")]
    [InlineData("Yanki:Media:RingSeconds", "9", "RingSeconds")]
    [InlineData("Yanki:Media:RingSeconds", "121", "RingSeconds")]
    [InlineData("Yanki:Media:RingLimit", "51", "RingLimit must be between 2 and 50")]
    [InlineData("Yanki:Media:ParticipantLimit", "501", "ParticipantLimit must be between 2 and 500")]
    [InlineData("Yanki:Media:ParticipantLimit", "5", "RingLimit must not be larger")]
    public void A_media_setting_out_of_its_rule_is_refused(string key, string value, string expected)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Yanki:Media:Nodes:0:Name"] = "media-01",
            ["Yanki:Media:Nodes:0:Url"] = "http://media-01.corp.example:7880",
            [key] = value,
        };
        OptionsValidationException refused = Assert.Throws<OptionsValidationException>(() => Bind(settings));
        Assert.Contains(refused.Failures, failure => failure.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Two_media_nodes_may_not_share_a_name()
    {
        OptionsValidationException refused = Assert.Throws<OptionsValidationException>(() => Bind(new Dictionary<string, string?>
        {
            ["Yanki:Media:Nodes:0:Name"] = "media-01",
            ["Yanki:Media:Nodes:0:Url"] = "http://media-01.corp.example:7880",
            ["Yanki:Media:Nodes:1:Name"] = "media-01",
            ["Yanki:Media:Nodes:1:Url"] = "https://media-02.corp.example",
        }));
        Assert.Contains(refused.Failures, failure => failure.Contains("unique", StringComparison.Ordinal));
    }

    [Fact]
    public void Push_on_needs_its_list_and_a_relay_unless_it_sends_directly()
    {
        OptionsValidationException refused = Assert.Throws<OptionsValidationException>(() => Bind(new Dictionary<string, string?>
        {
            ["Yanki:Push:Enabled"] = "true",
        }));
        Assert.Contains(refused.Failures, failure => failure.Contains("AllowedHosts", StringComparison.Ordinal));
        Assert.Contains(refused.Failures, failure => failure.Contains("Relay:Url", StringComparison.Ordinal));
        Assert.Contains(refused.Failures, failure => failure.Contains("Relay:AllowedThumbprints", StringComparison.Ordinal));

        (_, PushOptions direct) = Bind(new Dictionary<string, string?>
        {
            ["Yanki:Push:Enabled"] = "true",
            ["Yanki:Push:DirectSend"] = "true",
            ["Yanki:Push:AllowedHosts:0"] = "notify.windows.com",
        });
        Assert.True(direct.DirectSend);

        (_, PushOptions relayed) = Bind(new Dictionary<string, string?>
        {
            ["Yanki:Push:Enabled"] = "true",
            ["Yanki:Push:AllowedHosts:0"] = "notify.windows.com",
            ["Yanki:Push:Relay:Url"] = "https://relay.corp.example:9445",
            ["Yanki:Push:Relay:AllowedSubjects:0"] = "CN=relay.corp.example",
        });
        Assert.Equal("https://relay.corp.example:9445", relayed.Relay.Url);
    }

    [Theory]
    [InlineData("Yanki:Push:AllowedHosts:0", "*.notify.windows.com")]
    [InlineData("Yanki:Push:AllowedHosts:0", "https://fcm.googleapis.com")]
    [InlineData("Yanki:Push:AllowedHosts:0", "com")]
    [InlineData("Yanki:Push:AllowedHosts:0", "10.0.0.5")]
    [InlineData("Yanki:Push:Relay:Url", "http://relay.corp.example:9445")]
    [InlineData("Yanki:Push:Relay:Url", "https://relay.corp.example:9445/push")]
    [InlineData("Yanki:Push:Relay:AllowedThumbprints:0", "abc")]
    public void A_push_value_out_of_its_rule_is_refused_even_while_push_is_off(string key, string value) =>
        Assert.Throws<OptionsValidationException>(() => Bind(new Dictionary<string, string?> { [key] = value }));

    [Fact]
    public void The_allow_list_matches_whole_labels_on_https_443_only()
    {
        var list = new PushHostAllowList(["notify.windows.com", "fcm.googleapis.com"]);
        Assert.Equal(PushRefusal.None, list.Check(new Uri("https://db5p.notify.windows.com/w/?token=x")));
        Assert.Equal(PushRefusal.None, list.Check(new Uri("https://FCM.googleapis.com/fcm/send/x")));
        Assert.Equal(PushRefusal.NotAllowed, list.Check(new Uri("https://evilnotify.windows.com/w")));
        Assert.Equal(PushRefusal.NotAllowed, list.Check(new Uri("https://notify.windows.com.corp.example/w")));
        Assert.Equal(PushRefusal.NotHttps443, list.Check(new Uri("http://db5p.notify.windows.com/w")));
        Assert.Equal(PushRefusal.NotHttps443, list.Check(new Uri("https://db5p.notify.windows.com:8443/w")));
    }

    private static (int Min, int Max) RangeOf(string property)
    {
        RangeAttribute range = typeof(MediaOptions).GetProperty(property)!.GetCustomAttribute<RangeAttribute>()!;
        return (Convert.ToInt32(range.Minimum, CultureInfo.InvariantCulture), Convert.ToInt32(range.Maximum, CultureInfo.InvariantCulture));
    }

    private static (MediaOptions Media, PushOptions Push) Bind(Dictionary<string, string?> settings)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddYankiMediaOptions(configuration);
        services.AddYankiPushOptions(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IOptions<MediaOptions>>().Value, provider.GetRequiredService<IOptions<PushOptions>>().Value);
    }
}
