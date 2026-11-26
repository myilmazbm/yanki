using System.Text.Json;
using Yanki.Core.Identity;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.UnitTests.Identity.SignIn.Oidc;

/// <summary>The OIDC source config: the client secret is written through the protector and never read back.</summary>
public sealed class OidcSourceConfigHandlerTests
{
    private const string Secret = "client-secret-value-123";
    private static readonly Guid DirectorySource = Guid.Parse("5c1e3f2a-7d4b-4c8e-9a1f-0b2c3d4e5f60");

    private readonly FakeProtector _protector = new();

    private OidcSourceConfigHandler Handler => new(_protector);

    [Fact]
    public async Task The_secret_is_stored_only_protected_and_a_read_says_only_that_it_is_set()
    {
        IdentitySourceConfigResult result = await Handler.PrepareAsync(Input(), null, CancellationToken.None);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.DoesNotContain(Secret, result.Config, StringComparison.Ordinal);
        Assert.Contains("\"clientSecretProtected\":\"dp1:protected:", result.Config, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, result.ToString(), StringComparison.Ordinal);

        string redacted = Handler.Redact(result.Config!);
        Assert.DoesNotContain("dp1:", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("clientSecretProtected", redacted, StringComparison.Ordinal);
        using JsonDocument read = JsonDocument.Parse(redacted);
        Assert.True(read.RootElement.GetProperty("clientSecretSet").GetBoolean());
        Assert.Equal("https://adfs.corp.example/adfs/.well-known/openid-configuration", read.RootElement.GetProperty("metadataAddress").GetString());
        Assert.Equal(["RS256"], read.RootElement.GetProperty("allowedAlgorithms").EnumerateArray().Select(static e => e.GetString()));
        Assert.Equal(["openid"], read.RootElement.GetProperty("scopes").EnumerateArray().Select(static e => e.GetString()));
    }

    [Fact]
    public async Task An_update_without_the_secret_keeps_the_stored_one_and_a_read_object_can_be_sent_back()
    {
        IdentitySourceConfigResult created = await Handler.PrepareAsync(Input(), null, CancellationToken.None);
        string read = Handler.Redact(created.Config!);

        using JsonDocument roundTrip = JsonDocument.Parse(read);
        IdentitySourceConfigResult updated = await Handler.PrepareAsync(roundTrip.RootElement, created.Config, CancellationToken.None);

        Assert.True(updated.IsValid, string.Join("; ", updated.Errors));
        Assert.Equal(
            OidcSourceConfig.TryParse(created.Config)!.ClientSecretProtected,
            OidcSourceConfig.TryParse(updated.Config)!.ClientSecretProtected);
        Assert.Equal(1, _protector.Calls);

        IdentitySourceConfigResult withoutAnySecret = await Handler.PrepareAsync(roundTrip.RootElement, null, CancellationToken.None);
        Assert.Contains("clientSecret is required.", withoutAnySecret.Errors);
    }

    [Theory]
    [InlineData("issuer", "https://attacker.example/adfs")]
    [InlineData("metadataAddress", "https://attacker.example/.well-known/openid-configuration")]
    [InlineData("clientId", "another-client")]
    public async Task An_update_that_changes_the_provider_without_a_new_secret_is_refused(string field, string value)
    {
        IdentitySourceConfigResult created = await Handler.PrepareAsync(Input(), null, CancellationToken.None);
        var read = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(Handler.Redact(created.Config!))!;
        read[field] = value;

        using JsonDocument changed = JsonDocument.Parse(read.ToJsonString());
        IdentitySourceConfigResult updated = await Handler.PrepareAsync(changed.RootElement, created.Config, CancellationToken.None);

        Assert.False(updated.IsValid);
        Assert.Null(updated.Config);
        Assert.Contains("clientSecret is required when issuer, metadataAddress or clientId changes.", updated.Errors);
    }

    [Theory]
    [InlineData("email")]
    [InlineData("upn")]
    [InlineData("UPN")]
    [InlineData("preferred_username")]
    [InlineData("unique_name")]
    [InlineData("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn")]
    public async Task A_user_claim_that_can_change_is_refused(string claim)
    {
        IdentitySourceConfigResult result = await Handler.PrepareAsync(Input(userIdClaim: claim), null, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Contains("immutable", StringComparison.Ordinal));
        Assert.Equal(0, _protector.Calls);
    }

    [Theory]
    [InlineData("""["none"]""")]
    [InlineData("""["HS256"]""")]
    [InlineData("""["RS256","HS512"]""")]
    [InlineData("""[]""")]
    public async Task Only_asymmetric_algorithms_may_be_allowed(string algorithms)
    {
        IdentitySourceConfigResult result = await Handler.PrepareAsync(Input(extra: $",\"allowedAlgorithms\":{algorithms}"), null, CancellationToken.None);

        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("\"issuer\":\"http://adfs.corp.example/adfs\"")]
    [InlineData("\"issuer\":\"https://adfs.corp.example/adfs?x=1\"")]
    [InlineData("\"clientSecretProtected\":\"dp1:injected\"")]
    [InlineData("\"directorySourceId\":\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("\"scopes\":[\"openid profile\"]")]
    public async Task Invalid_or_unknown_fields_are_refused_without_storing_anything(string field)
    {
        string name = field[1..field.IndexOf('"', 1)];
        IdentitySourceConfigResult result = await Handler.PrepareAsync(Input(replace: (name, field)), null, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        Assert.Equal(0, _protector.Calls);
    }

    [Fact]
    public async Task A_node_without_secret_protection_refuses_the_config_with_the_reason()
    {
        _protector.Unavailable = true;

        IdentitySourceConfigResult result = await Handler.PrepareAsync(Input(), null, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Contains("ProtectionDescriptor", StringComparison.Ordinal));
    }

    private static JsonElement Input(string userIdClaim = "objectguid", string extra = "", (string Name, string Field)? replace = null)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["issuer"] = "\"issuer\":\"https://adfs.corp.example/adfs\"",
            ["clientId"] = "\"clientId\":\"yanki\"",
            ["clientSecret"] = $"\"clientSecret\":\"{Secret}\"",
            ["userIdClaim"] = $"\"userIdClaim\":\"{userIdClaim}\"",
            ["directorySourceId"] = $"\"directorySourceId\":\"{DirectorySource}\"",
        };
        if (replace is { } r)
        {
            fields[r.Name] = r.Field;
        }

        using JsonDocument document = JsonDocument.Parse("{" + string.Join(',', fields.Values) + extra + "}");
        return document.RootElement.Clone();
    }

    private sealed class FakeProtector : ISecretProtector
    {
        public int Calls { get; private set; }

        public bool Unavailable { get; set; }

        public ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken)
        {
            if (Unavailable)
            {
                throw new InvalidOperationException("Yanki:Identity:KeyRing:ProtectionDescriptor is not set.");
            }

            Calls++;
            return ValueTask.FromResult("dp1:protected:" + Convert.ToBase64String(Guid.NewGuid().ToByteArray()));
        }

        public ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
