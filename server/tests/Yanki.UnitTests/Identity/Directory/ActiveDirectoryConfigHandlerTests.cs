using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yanki.Core.Identity;
using Yanki.Identity.Directory;

namespace Yanki.UnitTests.Identity.Directory;

/// <summary>The stored configuration of an Active Directory source: validation, and a secret that is written, never read.</summary>
public sealed class ActiveDirectoryConfigHandlerTests
{
    private const string Minimal = """{"domain":"corp.example","baseDn":"DC=corp,DC=example"}""";

    private readonly ActiveDirectoryConfigHandler _handler = new(new ReversingProtector());

    [Fact]
    public async Task A_valid_config_is_stored_with_defaults_applied_at_use()
    {
        IdentitySourceConfigResult result = await PrepareAsync(
            """{"domain":"Corp.Example","servers":["dc1.corp.example","192.0.2.10"],"baseDn":"DC=corp,DC=example","upnSuffixes":["Corp.Example"],"adminGroupDn":"CN=Admins,DC=corp,DC=example","globalCatalog":true}""");

        Assert.True(result.IsValid, string.Join(" ", result.Errors));
        ActiveDirectorySourceConfig config = ActiveDirectorySourceConfig.Parse(result.Config);
        Assert.Equal("corp.example", config.Domain);
        Assert.Equal(["corp.example"], config.UpnSuffixes.ToArray());
        Assert.Equal(3269, config.EffectivePort); // global catalog over TLS
        Assert.Equal(LdapTransport.Ldaps, config.Transport);
    }

    [Theory]
    [InlineData("""{"baseDn":"DC=corp,DC=example"}""", "'domain' is required")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","transport":"ldap"}""", "an unprotected transport does not exist")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","userFilter":"(a=1))(|(b=2)"}""", "'userFilter'")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","servers":["dc1;rm -rf"]}""", "'servers'")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","bindPasswordProtected":"dp1:forged"}""", "Unknown property 'bindPasswordProtected'")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","bindPassword":"x"}""", "needs 'bindUser'")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","bindUser":"svc@corp.example"}""", "'bindPassword' is required")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","syncIntervalMinutes":1}""", "'syncIntervalMinutes'")]
    [InlineData("""{"domain":"corp.example","baseDn":"DC=corp,DC=example","upnSuffixes":["a.example","A.example"]}""", "twice")]
    public async Task Invalid_input_is_refused_with_a_message(string input, string expected)
    {
        IdentitySourceConfigResult result = await PrepareAsync(input);

        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        Assert.Contains(result.Errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_bind_password_is_stored_protected_and_never_read_back()
    {
        IdentitySourceConfigResult created = await PrepareAsync(
            """{"domain":"other.example","servers":["dc1.other.example"],"baseDn":"DC=other,DC=example","bindUser":"svc@other.example","bindPassword":"Bind-Secret-42"}""");

        Assert.True(created.IsValid);
        Assert.DoesNotContain("Bind-Secret-42", created.Config, StringComparison.Ordinal);
        Assert.DoesNotContain("Bind-Secret-42", created.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("dp1:", ActiveDirectorySourceConfig.Parse(created.Config).BindPasswordProtected, StringComparison.Ordinal);

        string read = _handler.Redact(created.Config!);
        using JsonDocument redacted = JsonDocument.Parse(read);
        Assert.False(redacted.RootElement.TryGetProperty("bindPasswordProtected", out _));
        Assert.False(redacted.RootElement.TryGetProperty("bindPassword", out _));
        Assert.True(redacted.RootElement.GetProperty("bindPasswordSet").GetBoolean());
        Assert.DoesNotContain("dp1:", read, StringComparison.Ordinal);

        // An update that echoes the redacted read keeps the secret for the same bind account...
        IdentitySourceConfigResult updated = await PrepareAsync(read, created.Config);
        Assert.True(updated.IsValid, string.Join(" ", updated.Errors));
        Assert.Equal(
            ActiveDirectorySourceConfig.Parse(created.Config).BindPasswordProtected,
            ActiveDirectorySourceConfig.Parse(updated.Config).BindPasswordProtected);

        // ...but not for another account.
        string otherAccount = read.Replace("svc@other.example", "admin@other.example", StringComparison.Ordinal);
        Assert.False((await PrepareAsync(otherAccount, created.Config)).IsValid);

        // ...nor when the update points the same account somewhere else: the secret would go to that host.
        foreach ((string property, JsonNode value) in new (string, JsonNode)[]
                 {
                     ("servers", new JsonArray("dc9.attacker.example")),
                     ("domain", JsonValue.Create("attacker.example")),
                     ("port", JsonValue.Create(3269)),
                     ("transport", JsonValue.Create("negotiate")),
                     ("globalCatalog", JsonValue.Create(true)),
                 })
        {
            JsonObject moved = JsonNode.Parse(read)!.AsObject();
            moved[property] = value;
            IdentitySourceConfigResult refused = await PrepareAsync(moved.ToJsonString(), created.Config);
            Assert.False(refused.IsValid, property);
            Assert.Contains(refused.Errors, e => e.Contains("'bindPassword' is required", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Without_a_key_ring_a_secret_is_refused_not_stored_in_clear()
    {
        var handler = new ActiveDirectoryConfigHandler(new UnconfiguredProtector());
        using JsonDocument input = JsonDocument.Parse(
            """{"domain":"other.example","baseDn":"DC=other,DC=example","bindUser":"svc@other.example","bindPassword":"Bind-Secret-42"}""");

        IdentitySourceConfigResult result = await handler.PrepareAsync(input.RootElement, null, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("doctor keyring", StringComparison.Ordinal));
    }

    [Fact]
    public void Redacting_a_config_without_secret_says_so() =>
        Assert.Contains("\"bindPasswordSet\":false", _handler.Redact(Minimal), StringComparison.Ordinal);

    private async Task<IdentitySourceConfigResult> PrepareAsync(string input, string? existing = null)
    {
        using JsonDocument document = JsonDocument.Parse(input);
        return await _handler.PrepareAsync(document.RootElement, existing, CancellationToken.None);
    }

    private sealed class ReversingProtector : ISecretProtector
    {
        public ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken) =>
            ValueTask.FromResult("dp1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(secret.Reverse().ToArray()))));

        public ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class UnconfiguredProtector : ISecretProtector
    {
        public ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Yanki:Identity:KeyRing:ProtectionDescriptor is not set.");

        public ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
