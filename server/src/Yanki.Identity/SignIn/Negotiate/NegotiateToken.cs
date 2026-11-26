using System.Formats.Asn1;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>What a Negotiate token from the client leads to, as far as K5 cares.</summary>
internal enum NegotiateTokenKind
{
    /// <summary>A Kerberos token, or an SPNEGO message that offers Kerberos and carries no NTLM.</summary>
    Kerberos,

    /// <summary>A raw NTLMSSP message, or an SPNEGO message that carries one or offers only NTLM.</summary>
    Ntlm,

    /// <summary>Not base64, not a GSS-API token, or a mechanism this endpoint does not know.</summary>
    Unrecognized,
}

/// <summary>
/// Classifies the client's token before it reaches SSPI, so that with NTLM off an NTLM message is never
/// handed to SSPI (which would check the password with a domain controller, counting a wrong one
/// towards the account's lockout). Reads only the framing: GSS-API (RFC 2743 section 3.1), SPNEGO
/// <c>NegTokenInit</c>/<c>NegTokenResp</c> (RFC 4178 section 4.2) and the NTLMSSP signature (MS-NLMP
/// 2.2.1). Fails closed: what it cannot read is <see cref="NegotiateTokenKind.Unrecognized"/>.
/// </summary>
internal static class NegotiateToken
{
    private const string SpnegoOid = "1.3.6.1.5.5.2";
    private const string KerberosOid = "1.2.840.113554.1.2.2";
    private const string MicrosoftKerberosOid = "1.2.840.48018.1.2.2";
    private const string KerberosUserToUserOid = "1.2.840.113554.1.2.2.3";
    private const string NtlmOid = "1.3.6.1.4.1.311.2.2.10";

    private static readonly Asn1Tag GssToken = new(TagClass.Application, 0, isConstructed: true);
    private static readonly Asn1Tag Context0 = new(TagClass.ContextSpecific, 0, isConstructed: true);
    private static readonly Asn1Tag Context1 = new(TagClass.ContextSpecific, 1, isConstructed: true);
    private static readonly Asn1Tag Context2 = new(TagClass.ContextSpecific, 2, isConstructed: true);

    /// <summary>Classifies the base64 token of an <c>Authorization: Negotiate</c> header.</summary>
    public static NegotiateTokenKind Classify(string base64Token)
    {
        ArgumentNullException.ThrowIfNull(base64Token);
        byte[] buffer = new byte[(base64Token.Length * 3 / 4) + 3];
        return Convert.TryFromBase64String(base64Token.Trim(), buffer, out int length) && length > 0
            ? Classify(buffer.AsMemory(0, length))
            : NegotiateTokenKind.Unrecognized;
    }

    /// <summary>Classifies a decoded token.</summary>
    public static NegotiateTokenKind Classify(ReadOnlyMemory<byte> token)
    {
        if (IsNtlmMessage(token.Span))
        {
            return NegotiateTokenKind.Ntlm;
        }

        try
        {
            var reader = new AsnReader(token, AsnEncodingRules.BER);
            Asn1Tag tag = reader.PeekTag();
            if (tag.HasSameClassAndValue(GssToken))
            {
                AsnReader gss = reader.ReadSequence(GssToken);
                string mechanism = gss.ReadObjectIdentifier();
                if (IsKerberos(mechanism))
                {
                    // A bare Kerberos token (what MIT clients send under "Negotiate").
                    return NegotiateTokenKind.Kerberos;
                }

                return mechanism == SpnegoOid ? ClassifyInit(gss.ReadSequence(Context0).ReadSequence()) : NegotiateTokenKind.Unrecognized;
            }

            if (tag.HasSameClassAndValue(Context1))
            {
                // A later leg of an SPNEGO handshake.
                return ClassifyResponse(reader.ReadSequence(Context1).ReadSequence());
            }

            return NegotiateTokenKind.Unrecognized;
        }
        catch (AsnContentException)
        {
            return NegotiateTokenKind.Unrecognized;
        }
    }

    private static NegotiateTokenKind ClassifyInit(AsnReader init)
    {
        bool offersKerberos = false;
        bool offersNtlm = false;
        ReadOnlyMemory<byte>? mechToken = null;
        while (init.HasData)
        {
            Asn1Tag tag = init.PeekTag();
            if (tag.HasSameClassAndValue(Context0))
            {
                AsnReader mechTypes = init.ReadSequence(Context0).ReadSequence();
                while (mechTypes.HasData)
                {
                    string mechanism = mechTypes.ReadObjectIdentifier();
                    offersKerberos |= IsKerberos(mechanism);
                    offersNtlm |= mechanism == NtlmOid;
                }
            }
            else if (tag.HasSameClassAndValue(Context2))
            {
                mechToken = init.ReadSequence(Context2).ReadOctetString();
            }
            else
            {
                init.ReadEncodedValue();
            }
        }

        if (mechToken is { } optimistic && IsNtlmMessage(optimistic.Span))
        {
            return NegotiateTokenKind.Ntlm;
        }

        if (offersKerberos)
        {
            return NegotiateTokenKind.Kerberos;
        }

        return offersNtlm ? NegotiateTokenKind.Ntlm : NegotiateTokenKind.Unrecognized;
    }

    private static NegotiateTokenKind ClassifyResponse(AsnReader response)
    {
        while (response.HasData)
        {
            Asn1Tag tag = response.PeekTag();
            if (tag.HasSameClassAndValue(Context1))
            {
                if (response.ReadSequence(Context1).ReadObjectIdentifier() == NtlmOid)
                {
                    return NegotiateTokenKind.Ntlm;
                }
            }
            else if (tag.HasSameClassAndValue(Context2))
            {
                if (IsNtlmMessage(response.ReadSequence(Context2).ReadOctetString()))
                {
                    return NegotiateTokenKind.Ntlm;
                }
            }
            else
            {
                response.ReadEncodedValue();
            }
        }

        return NegotiateTokenKind.Kerberos;
    }

    private static bool IsNtlmMessage(ReadOnlySpan<byte> token) => token.StartsWith("NTLMSSP\0"u8);

    private static bool IsKerberos(string mechanism) =>
        mechanism is KerberosOid or MicrosoftKerberosOid or KerberosUserToUserOid;
}
