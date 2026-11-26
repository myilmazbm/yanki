using System.Formats.Asn1;
using System.Security.Claims;
using Microsoft.Extensions.Time.Testing;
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
    [InlineData("\uFF4A\uFF44\uFF4F\uFF45@corp.example", "jdoe@corp.example")]
    [InlineData("\uFF2A\uFF24\uFF2F\uFF25@\uFF23\uFF2F\uFF32\uFF30.example", "jdoe@corp.example")]
    [InlineData("\u3086\u304D@corp.example", "\u30E6\u30AD@corp.example")]
    [InlineData("\uFF95\uFF77@corp.example", "\u30E6\u30AD@corp.example")]
    public void Spellings_that_Active_Directory_treats_as_one_name_share_one_key(string variant, string plain)
    {
        Assert.True(LdapSignInName.TryParse(variant, out LdapSignInName? a));
        Assert.True(LdapSignInName.TryParse(plain, out LdapSignInName? b));
        Assert.Equal(b.Key, a.Key);
    }

    [Fact]
    public void A_fullwidth_metacharacter_is_refused_as_the_one_it_stands_for()
    {
        // NFKC turns U+FF0A and U+FF08 into '*' and '(' before the name is checked.
        Assert.False(LdapSignInName.TryParse("\uFF0A@corp.example", out _));
        Assert.False(LdapSignInName.TryParse("u\uFF08ser@corp.example", out _));
        Assert.False(LdapSignInName.TryParse("us\uD800er@corp.example", out _));
        Assert.True(LdapSignInName.TryParse("\uFF4A\uFF44\uFF4F\uFF45@corp.example", out LdapSignInName? name));
        Assert.Equal("jdoe@corp.example", name.UserPrincipalName);
    }

    [Fact]
    public void Only_a_well_formed_name_has_a_key()
    {
        Assert.NotNull(LdapSignInName.KeyOf("user@corp.example"));
        Assert.Null(LdapSignInName.KeyOf("CORP\\user"));
        Assert.Null(LdapSignInName.KeyOf("Pa55word!"));
    }

    private const string Spnego = "1.3.6.1.5.5.2";
    private const string Kerberos = "1.2.840.113554.1.2.2";
    private const string MicrosoftKerberos = "1.2.840.48018.1.2.2";
    private const string Ntlm = "1.3.6.1.4.1.311.2.2.10";
    private const string Negoex = "1.3.6.1.4.1.311.2.2.30";

    private static readonly byte[] NtlmNegotiate = [.. "NTLMSSP\0"u8, 1, 0, 0, 0, 0x07, 0x82, 0x08, 0xa2];

    [Fact]
    public void A_raw_or_wrapped_NTLM_token_is_NTLM()
    {
        Assert.Equal(NegotiateTokenKind.Ntlm, NegotiateToken.Classify(Convert.ToBase64String(NtlmNegotiate)));
        Assert.StartsWith("TlRMTVNTUA", Convert.ToBase64String(NtlmNegotiate), StringComparison.Ordinal);

        // Optimistic NTLM token, even when Kerberos is offered first.
        Assert.Equal(NegotiateTokenKind.Ntlm, NegotiateToken.Classify(Base64(Init([MicrosoftKerberos, Kerberos, Ntlm], NtlmNegotiate))));

        // Only NTLM offered, no token yet.
        Assert.Equal(NegotiateTokenKind.Ntlm, NegotiateToken.Classify(Base64(Init([Ntlm], null))));

        // A later leg that carries NTLM, or names it as the chosen mechanism.
        Assert.Equal(NegotiateTokenKind.Ntlm, NegotiateToken.Classify(Base64(Response(null, NtlmNegotiate))));
        Assert.Equal(NegotiateTokenKind.Ntlm, NegotiateToken.Classify(Base64(Response(Ntlm, null))));
    }

    [Fact]
    public void A_Kerberos_token_is_Kerberos()
    {
        byte[] apReq = Gss(Kerberos, [0x01, 0x00, 0x6e, 0x00]);
        Assert.Equal(NegotiateTokenKind.Kerberos, NegotiateToken.Classify(Base64(apReq)));
        Assert.Equal(NegotiateTokenKind.Kerberos, NegotiateToken.Classify(Base64(Init([MicrosoftKerberos, Kerberos, Ntlm], apReq))));
        Assert.Equal(NegotiateTokenKind.Kerberos, NegotiateToken.Classify(Base64(Init([Negoex, MicrosoftKerberos, Ntlm], [.. "NEGOEXTS"u8]))));
        Assert.Equal(NegotiateTokenKind.Kerberos, NegotiateToken.Classify(Base64(Response(null, apReq))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAAAAAAAAAAAAAA")]
    [InlineData("YIIBAA==")]
    public void Anything_else_is_unrecognized(string token) =>
        Assert.Equal(NegotiateTokenKind.Unrecognized, NegotiateToken.Classify(token));

    [Fact]
    public void A_mechanism_list_without_Kerberos_or_NTLM_or_a_foreign_GSS_token_is_unrecognized()
    {
        Assert.Equal(NegotiateTokenKind.Unrecognized, NegotiateToken.Classify(Base64(Init([Negoex], null))));
        Assert.Equal(NegotiateTokenKind.Unrecognized, NegotiateToken.Classify(Base64(Gss("1.2.3.4", [0x00]))));
    }

    [Fact]
    public void Refusals_are_written_at_1_10_100_and_the_next_window_reports_the_last()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var gate = new SignInRefusalAuditGate(clock);
        TimeSpan window = TimeSpan.FromMinutes(5);

        var written = new List<SignInRefusalCount>();
        for (int i = 0; i < 123; i++)
        {
            if (gate.Next("address:192.0.2.7", window) is { } count)
            {
                written.Add(count);
            }
        }

        Assert.Equal([new(1, null), new(10, null), new(100, null)], written);
        Assert.Equal(new SignInRefusalCount(1, null), gate.Next("address:192.0.2.8", window));

        clock.Advance(window);
        Assert.Equal(new SignInRefusalCount(1, 123), gate.Next("address:192.0.2.7", window));
        Assert.Null(gate.Next("address:192.0.2.7", window));
        Assert.Equal(0, gate.Overflows);
    }

    [Fact]
    public void A_full_refusal_gate_counts_the_refusals_it_cannot_keep()
    {
        using var gate = new SignInRefusalAuditGate(new FakeTimeProvider(DateTimeOffset.UtcNow));
        TimeSpan window = TimeSpan.FromMinutes(5);
        for (int i = 0; i < SignInRefusalAuditGate.Capacity; i++)
        {
            gate.Next("address:" + i, window);
        }

        Assert.Equal(0, gate.Overflows);

        // A partition past the capacity is not kept: every refusal of it is a first one (and written).
        Assert.Equal(new SignInRefusalCount(1, null), gate.Next("address:spray", window));
        Assert.Equal(new SignInRefusalCount(1, null), gate.Next("address:spray", window));
        Assert.True(gate.Overflows >= 1);
    }

    [Fact]
    public void Only_the_configured_number_of_handshakes_per_address_is_in_SSPI_at_once()
    {
        using var throttle = new NegotiateSignInThrottle(
            Microsoft.Extensions.Options.Options.Create(new NegotiateSignInOptions { MaxConcurrentHandshakesPerClientAddress = 2 }),
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        using System.Threading.RateLimiting.RateLimitLease first = throttle.EnterHandshake("192.0.2.7");
        System.Threading.RateLimiting.RateLimitLease second = throttle.EnterHandshake("192.0.2.7");
        using System.Threading.RateLimiting.RateLimitLease third = throttle.EnterHandshake("192.0.2.7");
        using System.Threading.RateLimiting.RateLimitLease other = throttle.EnterHandshake("192.0.2.8");

        Assert.True(first.IsAcquired);
        Assert.True(second.IsAcquired);
        Assert.False(third.IsAcquired);
        Assert.True(other.IsAcquired);

        // A leg that leaves SSPI frees its slot.
        second.Dispose();
        using System.Threading.RateLimiting.RateLimitLease fourth = throttle.EnterHandshake("192.0.2.7");
        Assert.True(fourth.IsAcquired);
    }

    private static string Base64(byte[] token) => Convert.ToBase64String(token);

    private static byte[] Gss(string mechanism, byte[] inner)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 0, isConstructed: true)))
        {
            writer.WriteObjectIdentifier(mechanism);

            // Stands in for the mechanism's own token (for Kerberos: TOK_ID and the AP-REQ).
            writer.WriteOctetString(inner);
        }

        return writer.Encode();
    }

    private static byte[] Init(string[] mechanisms, byte[]? mechToken)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 0, isConstructed: true)))
        {
            writer.WriteObjectIdentifier(Spnego);
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (writer.PushSequence())
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                using (writer.PushSequence())
                {
                    foreach (string mechanism in mechanisms)
                    {
                        writer.WriteObjectIdentifier(mechanism);
                    }
                }

                if (mechToken is not null)
                {
                    using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
                    {
                        writer.WriteOctetString(mechToken);
                    }
                }
            }
        }

        return writer.Encode();
    }

    private static byte[] Response(string? supportedMech, byte[]? responseToken)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
        using (writer.PushSequence())
        {
            if (supportedMech is not null)
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                {
                    writer.WriteObjectIdentifier(supportedMech);
                }
            }

            if (responseToken is not null)
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
                {
                    writer.WriteOctetString(responseToken);
                }
            }
        }

        return writer.Encode();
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
