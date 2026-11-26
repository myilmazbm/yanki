using Yanki.Identity.SignIn.Oidc;

namespace Yanki.UnitTests.Identity.SignIn.Oidc;

/// <summary>Bounds of the OIDC node settings; a hand-over code never outlives the store's maximum.</summary>
public sealed class OidcOptionsValidationTests
{
    [Fact]
    public void The_defaults_are_valid() =>
        Assert.True(new OidcOptionsValidation().Validate(null, new OidcOptions()).Succeeded);

    [Theory]
    [InlineData("yanki://auth/oidc", true)]
    [InlineData("http://127.0.0.1:53682/", true)]
    [InlineData("https://app.corp.example/oidc", true)]
    [InlineData("http://app.corp.example/oidc", false)]
    [InlineData("yanki://auth/oidc#x", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("not a uri", false)]
    public void Native_redirect_uris(string uri, bool valid) =>
        Assert.Equal(valid, new OidcOptionsValidation().Validate(null, new OidcOptions { NativeRedirectUris = [uri] }).Succeeded);

    [Fact]
    public void A_hand_over_lifetime_above_the_store_maximum_is_refused() =>
        Assert.False(new OidcOptionsValidation().Validate(null, new OidcOptions { HandoffLifetime = TimeSpan.FromMinutes(6) }).Succeeded);

    [Theory]
    [InlineData("/", true)]
    [InlineData("/chats/1?x=1", true)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("", false)]
    public void Return_paths_are_local(string path, bool valid) => Assert.Equal(valid, OidcEndpoints.IsLocalPath(path));
}
