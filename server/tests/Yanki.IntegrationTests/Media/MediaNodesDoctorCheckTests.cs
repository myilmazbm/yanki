using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Calls;
using Yanki.Core.Diagnostics;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Host;
using Yanki.Media;
using Yanki.Media.LiveKit;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Media;

/// <summary>
/// M5 exit line 12 (<c>yanki doctor</c> checks the media node): the <c>media-nodes</c> check of a composed api node
/// against the fake LiveKit, the webhook's round trip through this node's own receiver. Each way a node can be wrong gives
/// its level, a line that names the node and what an administrator does about it, and no key name, secret or token. The
/// same check's passing path against the real server is <c>LiveKitRealServerTests</c>'.
/// </summary>
public sealed class MediaNodesDoctorCheckTests : IAsyncLifetime, IDisposable
{
    private const string PublicUrl = "https://yanki.corp.example";
    private static readonly MediaNodeKey KeyA = new("APIdoctorA", "secret-of-doctor-node-a-0123456789abcdef0123");
    private static readonly MediaNodeKey OtherKey = new("APIrotated", "secret-the-node-holds-instead-0123456789abcd");

    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "doctor-media-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLiveKit _livekit = new();
    private readonly FakeLiveKitNode _a;
    private readonly SwitchableKeys _keys = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public MediaNodesDoctorCheckTests()
    {
        _a = _livekit.AddNode("media-a", KeyA);
        _a.ServerVersion = LiveKitVersionProbe.PinnedVersion;
        _keys.Key = KeyA;
    }

    public async Task InitializeAsync()
    {
        _app = RoleHost.Build(
            "api",
            _dataDirectory,
            services =>
            {
                services.AddSingleton(_livekit.Transport());
                services.AddSingleton<IMediaNodeKeyStore>(_keys);
                services.AddSingleton<ICallStore>(new CallStoreStub());
                services.AddSingleton<IMediaEvents>(new RecordingMediaEvents());
                services.AddYankiMedia();
            },
            [
                $"Yanki:Media:Nodes:0:Name={_a.Name}",
                $"Yanki:Media:Nodes:0:Url={_a.Address}",
                $"Yanki:Server:PublicUrl={PublicUrl}",
            ]);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = RoleHost.ClientAddress(_app) };
        _livekit.WebhookClient = _client;
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        RoleHost.DeleteDataDirectory(_dataDirectory);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _livekit.Dispose();
    }

    [Fact]
    public async Task A_node_that_answers_with_its_key_runs_the_pinned_version_and_sends_its_webhook_here_is_ok()
    {
        DoctorResult result = await RunAsync();

        Assert.True(result.Severity == DoctorSeverity.Ok, result.Message);
        Assert.Equal(
            ["set", "yes", LiveKitVersionProbe.PinnedVersion, "received"],
            new[] { "key", "reachable", "version", "webhook" }.Select(d => result.Details![_a.Name + "." + d]));
        Assert.Empty(_a.Rooms);
        AssertNoSecret(result);
    }

    [Theory]
    [InlineData("no-key", DoctorSeverity.Error, "key", "missing", "no key is set; run 'yanki media-node set-key media-a --key-name <name> --secret-file -'")]
    [InlineData("unreadable-key", DoctorSeverity.Error, "key", "unreadable", "its key cannot be read on this machine (CryptographicException; see the key ring and sql checks)")]
    [InlineData("refused-key", DoctorSeverity.Error, "reachable", "key_refused", "refuses the key set for it: the key's name and secret must be in the node's 'keys'")]
    [InlineData("unreachable", DoctorSeverity.Error, "reachable", "unreachable", "does not answer the room service at http://media-a.livekit.test:7880/ (unreachable)")]
    [InlineData("no-probe-room", DoctorSeverity.Warning, "webhook", "not checked", "answers but did not create the doctor's probe room; version and webhook not checked")]
    [InlineData("other-version", DoctorSeverity.Warning, "version", "1.13.2", "runs LiveKit 1.13.2, not the pinned 1.14.0")]
    [InlineData("no-webhook", DoctorSeverity.Warning, "webhook", "not received", "its webhook.urls must be https://yanki.corp.example/internal/livekit/webhook/media-a and webhook.api_key the key set for it")]
    public async Task Each_way_a_node_is_wrong_gives_its_level_and_a_line_naming_the_node_and_the_fix(
        string wrong, DoctorSeverity severity, string detail, string value, string says)
    {
        switch (wrong)
        {
            case "no-key":
                _keys.Key = null;
                break;
            case "unreadable-key":
                _keys.Unreadable = true;
                break;
            case "refused-key":
                _a.Key = OtherKey;
                break;
            case "unreachable":
                _a.Die();
                break;
            case "no-probe-room":
                _a.BeforeAnswer = static (method, _) => method == "CreateRoom"
                    ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection reset (fake LiveKit).")
                    : Task.CompletedTask;
                break;
            case "other-version":
                _a.ServerVersion = "1.13.2";
                break;
            case "no-webhook":
                _a.Webhooks = FakeWebhookMode.Lose;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(wrong), wrong, null);
        }

        DoctorResult result = await RunAsync();

        Assert.Equal(severity, result.Severity);
        Assert.Equal(value, result.Details![_a.Name + "." + detail]);
        Assert.Contains("media node " + _a.Name, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(says, result.Message, StringComparison.Ordinal);
        AssertNoSecret(result);

        // Only the probe's own failures are warnings; a node that got as far as the probe room loses it again.
        if (severity == DoctorSeverity.Warning)
        {
            Assert.Empty(_a.Rooms);
        }
    }

    private Task<DoctorResult> RunAsync() =>
        _app.Services.GetServices<IDoctorCheck>().Single(c => c.Name == "media-nodes").RunAsync(CancellationToken.None);

    private static void AssertNoSecret(DoctorResult result)
    {
        string text = result.Message + "\n" + string.Join("\n", result.Details!.Select(d => d.Key + "=" + d.Value));
        foreach (string secret in new[] { KeyA.ApiKey, KeyA.ApiSecret, OtherKey.ApiKey, OtherKey.ApiSecret, FakeLiveKitNode.TurnPassword, "access_token", "eyJ" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    /// <summary>The node's key as the store would give it: set, missing, or unreadable on this machine (the key ring's case).</summary>
    private sealed class SwitchableKeys : IMediaNodeKeyStore
    {
        public MediaNodeKey? Key { get; set; }

        public bool Unreadable { get; set; }

        public ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken) =>
            Unreadable
                ? ValueTask.FromException<MediaNodeKey?>(new CryptographicException("The key ring cannot unprotect this blob (test)."))
                : ValueTask.FromResult(Key);

        public Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken)
        {
            Key = key;
            return Task.CompletedTask;
        }
    }
}
