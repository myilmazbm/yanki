using System.DirectoryServices.Protocols;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.UnitTests.Identity.Directory;

/// <summary>
/// The LDAP rules of docs/m1-plan.md section 4 at the level of this module: RFC 4515 escaping, no
/// unprotected or plain simple bind, no empty-password bind, no referrals, a timeout on every call,
/// and the mapping of Active Directory's bind sub-codes.
/// </summary>
public sealed class LdapRulesTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("*", "\\2a")]
    [InlineData("(", "\\28")]
    [InlineData(")", "\\29")]
    [InlineData("\\", "\\5c")]
    [InlineData("\0", "\\00")]
    [InlineData("ğ", "\\c4\\9f")]
    public void Filter_values_are_escaped_per_rfc_4515(string value, string escaped) =>
        Assert.Equal(escaped, LdapFilter.EscapeValue(value));

    [Fact]
    public void An_injection_attempt_stays_inside_its_assertion_value()
    {
        string filter = DirectoryAccountReader.UserFilter(Config(), DirectoryAccountReader.ByUpn("*)(objectClass=*))(|(cn=*")).ToString();

        Assert.Equal(
            "(&(objectCategory=person)(objectClass=user)(userPrincipalName=\\2a\\29\\28objectClass=\\2a\\29\\29\\28|\\28cn=\\2a))",
            filter);
    }

    [Fact]
    public void Binary_values_and_group_dns_are_escaped_too()
    {
        var guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        Assert.Equal("(objectGUID=\\33\\22\\11\\00\\55\\44\\77\\66\\88\\99\\aa\\bb\\cc\\dd\\ee\\ff)", DirectoryAccountReader.ByObjectGuid(guid).ToString());
        Assert.Equal(
            "(memberOf:1.2.840.113556.1.4.1941:=CN=Admins \\28Yanki\\29\\2a,DC=corp,DC=example)",
            LdapFilter.InChain("memberOf", "CN=Admins (Yanki)*,DC=corp,DC=example").ToString());
        Assert.Throws<ArgumentException>(() => LdapFilter.Equal("cn)(x", "v"));
    }

    [Theory]
    [InlineData("(department=*)", true)]
    [InlineData("(&(a=1)(b=\\29))", true)]
    [InlineData("department=*", false)]
    [InlineData("(a=1))(|(b=2)", false)]
    [InlineData("(a=1)(b=2)", false)]
    [InlineData("((a=1)", false)]
    public void The_administrators_filter_must_be_one_balanced_filter(string filter, bool valid) =>
        Assert.Equal(valid, LdapFilter.IsWellFormedRawFilter(filter));

    [Fact]
    public void A_password_never_crosses_an_unprotected_connection_in_a_simple_bind()
    {
        var ldaps = LdapConnectionPlan.For(Config(), TimeSpan.FromSeconds(5));
        var negotiate = LdapConnectionPlan.For(Config() with { Transport = LdapTransport.Negotiate }, TimeSpan.FromSeconds(5));
        LdapCredential account = LdapCredential.Account("user@corp.example", "pw");

        Assert.True(ldaps.UseSsl);
        Assert.Equal(LdapBindMethod.Simple, ldaps.BindMethodFor(account));
        Assert.Equal(LdapBindMethod.Negotiate, ldaps.BindMethodFor(LdapCredential.ServiceIdentity));

        Assert.False(negotiate.UseSsl);
        Assert.True(negotiate.SignAndSeal);
        Assert.Equal(LdapBindMethod.Negotiate, negotiate.BindMethodFor(account));
        Assert.Equal(LdapBindMethod.Negotiate, negotiate.BindMethodFor(LdapCredential.ServiceIdentity));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void An_empty_password_cannot_even_be_expressed_as_a_credential(string? password) =>
        Assert.Throws<ArgumentException>(() => LdapCredential.Account("user@corp.example", password!));

    [Fact]
    public void A_credential_never_prints_its_secret() =>
        Assert.DoesNotContain("s3cret", LdapCredential.Account("user@corp.example", "s3cret").ToString(), StringComparison.Ordinal);

    [Fact]
    public void The_wire_connection_disables_referrals_and_sets_the_timeout_and_protection()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The connector is Windows only, like production.
        }

        TimeSpan timeout = TimeSpan.FromSeconds(7);
        using (LdapConnection tls = ProtocolsLdapConnector.CreateConnection(
                   LdapConnectionPlan.For(Config(), timeout), LdapCredential.Account("user@corp.example", "pw")))
        {
            Assert.Equal(ReferralChasingOptions.None, tls.SessionOptions.ReferralChasing);
            Assert.Equal(3, tls.SessionOptions.ProtocolVersion);
            Assert.Equal(timeout, tls.Timeout);
            Assert.False(tls.AutoBind);
            Assert.Equal(AuthType.Basic, tls.AuthType);
        }

        using LdapConnection sealedBind = ProtocolsLdapConnector.CreateConnection(
            LdapConnectionPlan.For(Config() with { Transport = LdapTransport.Negotiate }, timeout), LdapCredential.Account("user@corp.example", "pw"));
        Assert.Equal(ReferralChasingOptions.None, sealedBind.SessionOptions.ReferralChasing);
        Assert.False(sealedBind.SessionOptions.SecureSocketLayer);
        Assert.True(sealedBind.SessionOptions.Signing);
        Assert.True(sealedBind.SessionOptions.Sealing);
        Assert.Equal(AuthType.Negotiate, sealedBind.AuthType);
    }

    [Theory]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 52e, v4563", "InvalidCredentials")]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 525, v4563", "InvalidCredentials")]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 533, v4563", "AccountDisabled")]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 701, v4563", "AccountDisabled")]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 775, v4563", "AccountLocked")]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 532, v4563", "PasswordExpired")]
    [InlineData(49, "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 773, v4563", "PasswordExpired")]
    [InlineData(49, null, "InvalidCredentials")]
    [InlineData(81, null, "Unavailable")]
    [InlineData(85, null, "Unavailable")]
    [InlineData(91, null, "Unavailable")]
    [InlineData(8, "00002028: LdapErr: DSID-0C090259, comment: The server requires binds to turn on integrity checking", "Refused")]
    public void Bind_failures_map_to_what_the_sign_in_needs(int code, string? message, string failure)
    {
        LdapOperationException mapped = LdapErrorMapper.Map(code, message);

        Assert.Equal(failure, mapped.Failure.ToString());
        Assert.DoesNotContain("DSID", mapped.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("user@corp.example", "corp.example")]
    [InlineData("User@CORP.Example", "corp.example")]
    [InlineData("first@last@corp.example", "corp.example")]
    [InlineData("@corp.example", null)]
    [InlineData("user@", null)]
    [InlineData("user", null)]
    [InlineData("user@corp example", null)]
    [InlineData("user@192.0.2.1:389", null)]
    [InlineData("", null)]
    public void Only_a_well_formed_suffix_is_used_for_routing(string upn, string? suffix) =>
        Assert.Equal(suffix, DirectoryCredentialVerifier.SuffixOf(upn));

    private static ActiveDirectorySourceConfig Config() => new()
    {
        Domain = "corp.example",
        BaseDn = "DC=corp,DC=example",
        Servers = ["dc1.corp.example"],
    };
}
