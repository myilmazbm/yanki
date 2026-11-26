using Yanki.Identity.SignIn.Oidc;

namespace Yanki.UnitTests.Identity.SignIn.Oidc;

/// <summary>
/// The immutable user claim in both forms ADFS can issue for <c>objectGUID</c>: GUID text, and
/// (its default) the base64 of the 16 bytes in AD's byte order.
/// </summary>
public sealed class OidcExternalIdTests
{
    // objectGUID {6f1e8a2c-3b4d-4e5f-8a9b-0c1d2e3f4a5b}: AD stores the first three fields little-endian.
    private const string GuidText = "6f1e8a2c-3b4d-4e5f-8a9b-0c1d2e3f4a5b";
    private static readonly byte[] AdBytes =
    [
        0x2c, 0x8a, 0x1e, 0x6f, 0x4d, 0x3b, 0x5f, 0x4e, 0x8a, 0x9b, 0x0c, 0x1d, 0x2e, 0x3f, 0x4a, 0x5b,
    ];

    [Theory]
    [InlineData(GuidText)]
    [InlineData("6F1E8A2C-3B4D-4E5F-8A9B-0C1D2E3F4A5B")]
    [InlineData("{6f1e8a2c-3b4d-4e5f-8a9b-0c1d2e3f4a5b}")]
    [InlineData("6f1e8a2c3b4d4e5f8a9b0c1d2e3f4a5b")]
    public void Guid_text_is_passed_unchanged(string claim) =>
        Assert.Equal(claim, OidcExternalId.Normalize(claim));

    [Fact]
    public void Base64_of_the_sixteen_bytes_becomes_the_guid_text_in_ad_byte_order()
    {
        string claim = Convert.ToBase64String(AdBytes);

        Assert.Equal(GuidText, OidcExternalId.Normalize(claim));
    }

    [Theory]
    [InlineData("not a guid")]
    [InlineData("user@corp.example")]
    [InlineData("LIOebzs7X06KmwwdLj9K")] // base64 of 15 bytes
    [InlineData("LIOebzs7X06KmwwdLj9KW1s=")] // base64 of 17 bytes
    [InlineData("LIOebzs7X06KmwwdLj9KW!==")] // 24 characters, not base64
    public void Anything_else_is_passed_unchanged(string claim) =>
        Assert.Equal(claim, OidcExternalId.Normalize(claim));
}
