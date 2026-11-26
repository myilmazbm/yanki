using Yanki.Core.Configuration;
using Yanki.Core.Sessions;

namespace Yanki.UnitTests.Sessions;

/// <summary>The cookie origin rule of decision K7, case by case (docs/protocol.md "Uç nokta").</summary>
public sealed class OriginAllowListTests
{
    // A public url may carry a path; only its origin counts.
    private static readonly OriginAllowList List =
        OriginAllowList.FromServerOptions(new ServerOptions { PublicUrl = "https://yanki.test/app/" });

    [Theory]
    [InlineData("https://yanki.test", true)]
    [InlineData("HTTPS://Yanki.Test", true)]                // scheme and host are case-insensitive
    [InlineData("https://yanki.test:443", true)]            // explicit default port = implicit
    [InlineData("https://yanki.test:8443", false)]          // another port
    [InlineData("http://yanki.test", false)]                // another scheme
    [InlineData("http://yanki.test:443", false)]
    [InlineData("https://yanki.test.", false)]              // trailing dot is another host
    [InlineData("https://app.yanki.test", false)]           // subdomain
    [InlineData("https://yanki.test.example", false)]       // suffix trick
    [InlineData("https://yanki.test/", false)]              // not a serialized origin
    [InlineData("https://yanki.test/app", false)]
    [InlineData("https://yanki.test?x=1", false)]
    [InlineData("https://user@yanki.test", false)]
    [InlineData("wss://yanki.test", false)]
    [InlineData("null", false)]                             // opaque origin
    [InlineData("", false)]                                 // header present but empty
    [InlineData(null, false)]                               // no Origin header (non-browser client)
    public void Only_the_exact_public_origin_is_allowed(string? origin, bool allowed) =>
        Assert.Equal(allowed, List.IsAllowed(origin));

    [Fact]
    public void Without_a_public_url_no_origin_is_allowed()
    {
        var list = OriginAllowList.FromServerOptions(new ServerOptions());

        Assert.Equal(0, list.Count);
        Assert.False(list.IsAllowed("https://localhost:8443"));
    }
}
