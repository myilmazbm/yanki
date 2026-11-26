using System.Security.Claims;
using Yanki.Core.Domain;
using Yanki.Identity.SignIn.Ldap;
using Yanki.Identity.SignIn.Negotiate;

namespace Yanki.UnitTests.Identity.SignIn;

public sealed class SignInPrimitivesTests
{
    [Theory]
    [InlineData("user@corp.example")]
    [InlineData("First.Last@Corp.Example")]
    [InlineData("o'brien+test#1@sub.corp-1.example")]
    [InlineData("user@corp")]
    public void A_plain_upn_is_accepted(string raw)
    {
        Assert.True(LdapSignInName.TryParse(raw, out LdapSignInName? name));
        Assert.Equal(raw, name.UserPrincipalName);
        Assert.DoesNotContain(raw, name.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("user")]
    [InlineData("CORP\\user")]
    [InlineData("@corp.example")]
    [InlineData("user@")]
    [InlineData("a@b@corp.example")]
    [InlineData("user@ldap://192.0.2.10")]
    [InlineData("user@192.0.2.10")]
    [InlineData("user@[192.0.2.10]")]
    [InlineData("user@corp.example:636")]
    [InlineData("user@corp.example/x")]
    [InlineData("user@corp..example")]
    [InlineData("user@.corp.example")]
    [InlineData("user@corp.example.")]
    [InlineData("user@-corp.example")]
    [InlineData("user@corp-.example")]
    [InlineData("user@corp.123")]
    [InlineData("user@kórp.example")]
    [InlineData("*@corp.example")]
    [InlineData("u(ser@corp.example")]
    [InlineData("u)ser@corp.example")]
    [InlineData("us\0er@corp.example")]
    [InlineData("us er@corp.example")]
    [InlineData("us\ter@corp.example")]
    [InlineData("u=s,e;r@corp.example")]
    public void Anything_that_is_not_a_plain_upn_is_refused(string? raw) =>
        Assert.False(LdapSignInName.TryParse(raw, out _));

    [Fact]
    public void Overlong_names_and_labels_are_refused()
    {
        Assert.False(LdapSignInName.TryParse(new string('u', 250) + "@corp.example", out _));
        Assert.False(LdapSignInName.TryParse("user@" + new string('a', 64) + ".example", out _));
        Assert.True(LdapSignInName.TryParse("user@" + new string('a', 63) + ".example", out _));
    }

    [Fact]
    public void The_key_ignores_case_and_surrounding_space_and_hides_the_name()
    {
        Assert.True(LdapSignInName.TryParse(" User@Corp.Example ", out LdapSignInName? a));
        Assert.True(LdapSignInName.TryParse("user@corp.example", out LdapSignInName? b));

        Assert.Equal(a.Key, b.Key);
        Assert.Equal(64, a.Key.Length);
        Assert.Equal("User@Corp.Example", a.UserPrincipalName);
        Assert.DoesNotContain("corp", a.Key, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Kerberos", SessionAuthMethod.Kerberos)]
    [InlineData("kerberos", SessionAuthMethod.Kerberos)]
    [InlineData("NTLM", SessionAuthMethod.Ntlm)]
    [InlineData("Negotiate", SessionAuthMethod.Unknown)]
    [InlineData("Basic", SessionAuthMethod.Unknown)]
    [InlineData("", SessionAuthMethod.Unknown)]
    public void The_method_is_the_negotiated_package_and_anything_else_is_unknown(string package, SessionAuthMethod expected)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.PrimarySid, "S-1-5-21-1-2-3-1001")], package));
        Assert.Equal(package.Length == 0 ? SessionAuthMethod.Unknown : expected, NegotiatedIdentity.From(principal).Method);
    }

    [Fact]
    public void Only_the_primary_sid_is_read_never_a_group_or_history_sid()
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.GroupSid, "S-1-5-21-1-2-3-512"),
                new Claim("http://schemas.microsoft.com/ws/2008/06/identity/claims/sidhistory", "S-1-5-21-9-9-9-1001"),
            ],
            "Kerberos");

        Assert.Null(NegotiatedIdentity.From(new ClaimsPrincipal(identity)).Sid);

        identity.AddClaim(new Claim(ClaimTypes.PrimarySid, "S-1-5-21-1-2-3-1001"));
        Assert.Equal("S-1-5-21-1-2-3-1001", NegotiatedIdentity.From(new ClaimsPrincipal(identity)).Sid);

        // Not a SID: ignored, so the sign-in is refused rather than looked up.
        var bogus = new ClaimsIdentity([new Claim(ClaimTypes.PrimarySid, "user@corp.example")], "Kerberos");
        Assert.Null(NegotiatedIdentity.From(new ClaimsPrincipal(bogus)).Sid);
    }

    [Fact]
    public void An_unauthenticated_principal_is_no_identity()
    {
        Assert.Equal(SessionAuthMethod.Unknown, NegotiatedIdentity.From(new ClaimsPrincipal(new ClaimsIdentity())).Method);
        Assert.Equal(SessionAuthMethod.Unknown, NegotiatedIdentity.From(null).Method);
    }

    [Fact]
    public void The_audit_data_holds_the_outcome_method_source_and_sid_only()
    {
        var source = Guid.Parse("6f1c3f2e-0000-4000-8000-000000000001");
        string data = SqlSignInAuditLog.Data(new SignInAuditEntry(
            SignInAuditActions.NegotiateRefused,
            "unknown_user",
            System.Net.IPAddress.Parse("192.0.2.7"),
            IdentitySourceId: source,
            Method: SessionAuthMethod.Kerberos,
            Sid: "S-1-5-21-1-2-3-1001"));

        Assert.Equal(
            """{"outcome":"unknown_user","method":"kerberos","source":"6f1c3f2e-0000-4000-8000-000000000001","sid":"S-1-5-21-1-2-3-1001"}""",
            data);
        Assert.Equal("""{"outcome":"empty_password"}""", SqlSignInAuditLog.Data(new SignInAuditEntry(SignInAuditActions.LdapRefused, "empty_password", null)));
    }

    [Fact]
    public void The_request_never_prints_its_password()
    {
        var request = new LdapSignInRequest { UserName = "user@corp.example", Password = "Secret-1" };
        Assert.DoesNotContain("Secret-1", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("user@corp.example", request.ToString(), StringComparison.Ordinal);
    }
}
