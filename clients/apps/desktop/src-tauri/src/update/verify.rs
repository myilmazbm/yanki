//! The shell's rule for one answer of `GET /updates/desktop/manifest` (docs/protocol.md "Güncellemeler (M4; T5, T6)",
//! "Kabuğun kuralı"), as pure logic. It agrees case for case with the server's reference
//! (`server/tests/Yanki.IntegrationTests/Updates/ReferenceShellVerifier.cs`): the same steps in the same order, each
//! refusing before the next one runs, with the same reasons. Nothing it reads makes it panic.
//!
//! 1. The envelope: a JSON object, `format` the number 1, `keyId`, `manifest`, `signature` strings.
//! 2. `keyId` names one of the trusted keys (compiled in; a test run may add one).
//! 3. `manifest` and `signature` decode (standard base64 with padding, ASCII white space ignored, as .NET's decoder
//!    does); the signature is 64 bytes (IEEE P1363 `r ‖ s`) and verifies, ECDSA P-256 / SHA-256, over exactly the
//!    decoded bytes. Only then are the bytes parsed.
//! 4. The manifest is a JSON object without a repeated key (on the path of objects, as the reference looks);
//!    `format` 1, `product`, `platform`, `channel` the shell's own.
//! 5. The form: `sequence` and `package.size` are canonical decimal `int64` strings (sequence at least 1);
//!    `version`, `package` and `publishedAt` all or none; `version` canonical `MAJOR.MINOR.BUILD` within the MSI's
//!    limits; `package.path` exactly the fixed prefix and the version; `package.sha256` 64 lower-case hex digits.
//! 6. The sequence: below the highest accepted, refused; equal with other bytes, refused; else it is remembered.
//! 7. No offer, or a version not greater than the running one: nothing to install.
//!
//! A property looked up by name takes its last occurrence (what .NET's `JsonElement.TryGetProperty` does), so the
//! envelope reads the same here and there.

use base64::alphabet;
use base64::engine::{DecodePaddingMode, GeneralPurpose, GeneralPurposeConfig};
use base64::Engine;
use p256::ecdsa::signature::Verifier;
use p256::ecdsa::{Signature, VerifyingKey};
use serde::de::{Deserialize, Deserializer, MapAccess, SeqAccess, Visitor};
use sha2::{Digest, Sha256};

pub const PRODUCT: &str = "yanki-desktop";
pub const PLATFORM: &str = "windows-x64";
pub const CHANNEL: &str = "stable";
/// `package.path` is this followed by the offered version; the shell joins it to the origin itself.
pub const PACKAGE_PATH_PREFIX: &str = "/updates/desktop/packages/";
pub const MANIFEST_PATH: &str = "/updates/desktop/manifest";

/// The DER prefix of a P-256 public key's SubjectPublicKeyInfo in its uncompressed form (id-ecPublicKey,
/// prime256v1, a 66-byte BIT STRING): the only form a trusted key is given in.
const SPKI_P256_PREFIX: [u8; 26] = [
    0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01, 0x06, 0x08, 0x2a, 0x86, 0x48, 0xce,
    0x3d, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00,
];

/// The decoder .NET's `Convert.TryFromBase64String` corresponds to: standard alphabet, padding required, trailing
/// bits not checked (white space is removed before).
const BASE64: GeneralPurpose = GeneralPurpose::new(
    &alphabet::STANDARD,
    GeneralPurposeConfig::new()
        .with_decode_allow_trailing_bits(true)
        .with_decode_padding_mode(DecodePaddingMode::RequireCanonical),
);

/// A key the shell trusts: its `keyId` and the key itself.
#[derive(Clone)]
pub struct TrustedKey {
    pub key_id: String,
    key: VerifyingKey,
}

impl std::fmt::Debug for TrustedKey {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("TrustedKey").field("key_id", &self.key_id).finish()
    }
}

/// `keyId` of a SubjectPublicKeyInfo DER: the first 8 bytes of its SHA-256, 16 lower-case hex digits.
pub fn key_id_of(spki: &[u8]) -> String {
    hex(&Sha256::digest(spki)[..8])
}

pub fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

impl TrustedKey {
    /// A P-256 key from its SubjectPublicKeyInfo DER, in standard base64.
    pub fn from_spki_base64(text: &str) -> Option<TrustedKey> {
        let der = decode_base64(text.trim())?;
        TrustedKey::from_spki(&der)
    }

    pub fn from_spki(der: &[u8]) -> Option<TrustedKey> {
        if der.len() != SPKI_P256_PREFIX.len() + 65 || der[..SPKI_P256_PREFIX.len()] != SPKI_P256_PREFIX {
            return None;
        }
        let key = VerifyingKey::from_sec1_bytes(&der[SPKI_P256_PREFIX.len()..]).ok()?;
        Some(TrustedKey { key_id: key_id_of(der), key })
    }
}

/// What the shell does with a manifest.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Verdict {
    /// Refused; nothing is remembered. The reason is the reference's.
    Refused(&'static str),
    /// Accepted (and to be remembered), nothing to install.
    Nothing,
    /// Accepted (and to be remembered); this version is newer than the running one.
    Install(Offer),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Offer {
    pub version: String,
    pub path: String,
    pub size: u64,
    /// 64 lower-case hex digits.
    pub sha256: String,
}

/// The highest sequence accepted so far and the manifest bytes accepted at it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Accepted {
    pub sequence: i64,
    pub manifest: Vec<u8>,
}

/// The outcome of one check: the verdict, and what to remember when it is not a refusal (to be stored before the
/// shell acts on the verdict).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Checked {
    pub verdict: Verdict,
    pub remember: Option<Accepted>,
    /// The offered version (when the manifest is accepted and offers one), also when it is not newer.
    pub offered: Option<String>,
}

fn refused(reason: &'static str) -> Checked {
    Checked { verdict: Verdict::Refused(reason), remember: None, offered: None }
}

/// Checks one answer of the manifest route against the trusted keys, the accepted state and the running version.
pub fn check(envelope: &[u8], keys: &[TrustedKey], accepted: Option<&Accepted>, running_version: &str) -> Checked {
    let Some((key_id, manifest_text, signature_text)) = read_envelope(envelope) else {
        return refused("envelope");
    };
    let Some(key) = keys.iter().rev().find(|k| k.key_id == key_id) else {
        return refused("unknown key");
    };
    let (Some(manifest), Some(signature)) = (decode_base64(&manifest_text), decode_base64(&signature_text)) else {
        return refused("signature");
    };
    if signature.len() != 64 {
        return refused("signature");
    }
    let verified = Signature::from_slice(&signature).map(|s| key.key.verify(&manifest, &s).is_ok()).unwrap_or(false);
    if !verified {
        return refused("signature");
    }

    let Ok(body) = serde_json::from_slice::<J>(&manifest) else {
        return refused("manifest form");
    };
    let J::Obj(_) = &body else {
        return refused("manifest form");
    };
    if has_repeated_key(&body) {
        return refused("repeated key");
    }
    let format_ok = matches!(body.get("format"), Some(J::Num(n)) if n.as_i64() == Some(1) && n.is_i64());
    if !format_ok
        || body.text("product") != Some(PRODUCT)
        || body.text("platform") != Some(PLATFORM)
        || body.text("channel") != Some(CHANNEL)
    {
        return refused("product, platform or channel");
    }
    let Some(sequence) = canonical_i64(body.text("sequence")).filter(|s| *s >= 1) else {
        return refused("manifest form");
    };

    let has_version = body.get("version").is_some();
    let package = body.get("package");
    let has_published = body.get("publishedAt").is_some();
    if has_version != package.is_some() || has_version != has_published {
        return refused("manifest form");
    }
    let mut offer = None;
    if has_version {
        let version = body.text("version");
        let package = package.filter(|p| matches!(p, J::Obj(_)));
        let path = package.and_then(|p| p.text("path"));
        let sha256 = package.and_then(|p| p.text("sha256"));
        let size = package.and_then(|p| canonical_i64(p.text("size"))).filter(|s| *s >= 1);
        let well_formed = match (version, path, sha256, size) {
            (Some(v), Some(p), Some(h), Some(_)) => {
                parse_version(v).is_some()
                    && p.strip_prefix(PACKAGE_PATH_PREFIX) == Some(v)
                    && h.len() == 64
                    && h.bytes().all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
                    && body.text("publishedAt").is_some()
            }
            _ => false,
        };
        if !well_formed {
            return refused("manifest form");
        }
        offer = Some(Offer {
            version: version.unwrap_or_default().to_string(),
            path: path.unwrap_or_default().to_string(),
            size: size.unwrap_or_default() as u64,
            sha256: sha256.unwrap_or_default().to_string(),
        });
    }

    if let Some(a) = accepted {
        if sequence < a.sequence || (sequence == a.sequence && manifest != a.manifest) {
            return refused("sequence");
        }
    }
    let remember = Some(Accepted { sequence, manifest });
    let offered = offer.as_ref().map(|o| o.version.clone());
    let newer = match (&offer, parse_version(running_version)) {
        (Some(o), Some(running)) => parse_version(&o.version).is_some_and(|candidate| candidate > running),
        _ => false,
    };
    let verdict = match offer {
        Some(o) if newer => Verdict::Install(o),
        _ => Verdict::Nothing,
    };
    Checked { verdict, remember, offered }
}

/// `MAJOR.MINOR.BUILD` in its one form, within the MSI's limits (255, 255, 65535); compares numerically.
pub fn parse_version(text: &str) -> Option<[u32; 3]> {
    let parts: Vec<&str> = text.split('.').collect();
    if parts.len() != 3 {
        return None;
    }
    let limits = [255i64, 255, 65_535];
    let mut out = [0u32; 3];
    for i in 0..3 {
        let v = canonical_i64(Some(parts[i]))?;
        if v > limits[i] {
            return None;
        }
        out[i] = v as u32;
    }
    Some(out)
}

/// A decimal int64 in its one form: digits only, no sign, no leading zero (except "0" itself).
fn canonical_i64(text: Option<&str>) -> Option<i64> {
    let t = text?;
    if t.is_empty() || t.len() > 19 || !t.bytes().all(|b| b.is_ascii_digit()) || (t.len() > 1 && t.starts_with('0')) {
        return None;
    }
    t.parse::<i64>().ok()
}

/// Standard base64 with padding; ASCII white space is ignored (as .NET's decoder ignores it).
pub fn decode_base64(text: &str) -> Option<Vec<u8>> {
    let compact: String = text.chars().filter(|c| !matches!(c, ' ' | '\t' | '\r' | '\n')).collect();
    BASE64.decode(compact.as_bytes()).ok()
}

fn read_envelope(bytes: &[u8]) -> Option<(String, String, String)> {
    let root = serde_json::from_slice::<J>(bytes).ok()?;
    let J::Obj(_) = &root else { return None };
    let format_ok = matches!(root.get("format"), Some(J::Num(n)) if n.as_i64() == Some(1) && n.is_i64());
    if !format_ok {
        return None;
    }
    Some((root.text("keyId")?.to_string(), root.text("manifest")?.to_string(), root.text("signature")?.to_string()))
}

// ---- a JSON tree that keeps repeated keys -------------------------------------------------------------------------

/// JSON as read, objects as ordered pairs (a repeated key stays visible; `serde_json::Value` would merge it).
#[derive(Debug)]
enum J {
    Obj(Vec<(String, J)>),
    Arr,
    Str(String),
    Num(serde_json::Number),
    Other,
}

impl J {
    /// The last property of that name (as .NET's `TryGetProperty`).
    fn get(&self, name: &str) -> Option<&J> {
        match self {
            J::Obj(pairs) => pairs.iter().rev().find(|(k, _)| k == name).map(|(_, v)| v),
            _ => None,
        }
    }

    fn text(&self, name: &str) -> Option<&str> {
        match self.get(name) {
            Some(J::Str(s)) => Some(s),
            _ => None,
        }
    }
}

/// The reference's rule: a repeated name in an object, or in an object that is a property's value (arrays are not
/// entered).
fn has_repeated_key(j: &J) -> bool {
    let J::Obj(pairs) = j else { return false };
    let mut seen = std::collections::HashSet::new();
    pairs.iter().any(|(k, v)| !seen.insert(k.as_str()) || has_repeated_key(v))
}

impl<'de> Deserialize<'de> for J {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<J, D::Error> {
        struct V;
        impl<'de> Visitor<'de> for V {
            type Value = J;
            fn expecting(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.write_str("JSON")
            }
            fn visit_bool<E>(self, _: bool) -> Result<J, E> {
                Ok(J::Other)
            }
            fn visit_i64<E>(self, v: i64) -> Result<J, E> {
                Ok(J::Num(v.into()))
            }
            fn visit_u64<E>(self, v: u64) -> Result<J, E> {
                Ok(J::Num(v.into()))
            }
            fn visit_f64<E>(self, v: f64) -> Result<J, E> {
                Ok(serde_json::Number::from_f64(v).map(J::Num).unwrap_or(J::Other))
            }
            fn visit_str<E>(self, v: &str) -> Result<J, E> {
                Ok(J::Str(v.to_string()))
            }
            fn visit_string<E>(self, v: String) -> Result<J, E> {
                Ok(J::Str(v))
            }
            fn visit_unit<E>(self) -> Result<J, E> {
                Ok(J::Other)
            }
            fn visit_none<E>(self) -> Result<J, E> {
                Ok(J::Other)
            }
            fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<J, A::Error> {
                while seq.next_element::<J>()?.is_some() {}
                Ok(J::Arr)
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<J, A::Error> {
                let mut pairs = Vec::new();
                while let Some((k, v)) = map.next_entry::<String, J>()? {
                    pairs.push((k, v));
                }
                Ok(J::Obj(pairs))
            }
        }
        d.deserialize_any(V)
    }
}

#[cfg(test)]
pub mod tests {
    use super::*;
    use base64::engine::general_purpose::STANDARD;
    use p256::ecdsa::signature::Signer;
    use p256::ecdsa::SigningKey;

    /// The worked example of `m4-updates-server` (an envelope signed by .NET's ECDsa with a key made for that run).
    const WORKED_KEY: &str = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQTnuRsC2FX46tDNcThIl5JWz2pg2AU2/b5GDA3BQfnwM6xtILn1m1du4WmSZsTy5Ig/A9cQJI6hZZWrS24nerw==";
    const WORKED_ENVELOPE: &str = r#"{"format":1,"keyId":"1fc61a322b8f633c","manifest":"eyJmb3JtYXQiOjEsInByb2R1Y3QiOiJ5YW5raS1kZXNrdG9wIiwicGxhdGZvcm0iOiJ3aW5kb3dzLXg2NCIsImNoYW5uZWwiOiJzdGFibGUiLCJzZXF1ZW5jZSI6IjQyIiwidmVyc2lvbiI6IjEuNC4wIiwicGFja2FnZSI6eyJwYXRoIjoiL3VwZGF0ZXMvZGVza3RvcC9wYWNrYWdlcy8xLjQuMCIsInNpemUiOiIzNiIsInNoYTI1NiI6ImE4MDBmNjBkMmZlYmM3ZDM0MWQwOWQwNDNkOTQ2Y2NiZTk0MDhjMTUzN2ZhMmM2NzUzYWNmMDgyNjQwZDRmMDUifSwicHVibGlzaGVkQXQiOiIyMDI2LTEyLTA2VDA5OjMwOjAwLjAwMFoifQ==","signature":"id1YUJLOqT6RnsxYG9DHNmoEVec+omvaib2prX5kmYFW/H/28k3VleGVSoIlMwlJdu4Tp5KcJAuhI41e/fCO1w=="}"#;

    /// A key made in memory for the test, as a trusted key and a signer of envelopes.
    pub struct TestKey {
        signing: SigningKey,
        pub trusted: TrustedKey,
    }

    impl TestKey {
        pub fn new(seed: u8) -> TestKey {
            let mut bytes = [0u8; 32];
            bytes[31] = seed.max(1);
            bytes[0] = 0x42;
            let signing = SigningKey::from_slice(&bytes).expect("scalar");
            let point = signing.verifying_key().to_sec1_point(false);
            let mut der = SPKI_P256_PREFIX.to_vec();
            der.extend_from_slice(point.as_bytes());
            TestKey { signing, trusted: TrustedKey::from_spki(&der).expect("spki") }
        }

        pub fn envelope(&self, manifest: &[u8]) -> Vec<u8> {
            let signature: Signature = self.signing.sign(manifest);
            serde_json::json!({
                "format": 1,
                "keyId": self.trusted.key_id,
                "manifest": STANDARD.encode(manifest),
                "signature": STANDARD.encode(signature.to_bytes()),
            })
            .to_string()
            .into_bytes()
        }
    }

    /// A canonical manifest as `yanki updates sign` writes it.
    pub fn manifest(sequence: u64, offer: Option<(&str, u64, &str)>) -> Vec<u8> {
        let mut text = format!(
            r#"{{"format":1,"product":"yanki-desktop","platform":"windows-x64","channel":"stable","sequence":"{sequence}""#
        );
        if let Some((version, size, sha)) = offer {
            text.push_str(&format!(
                r#","version":"{version}","package":{{"path":"/updates/desktop/packages/{version}","size":"{size}","sha256":"{sha}"}},"publishedAt":"2026-12-06T09:30:00.000Z""#
            ));
        }
        text.push('}');
        text.into_bytes()
    }

    const SHA: &str = "a800f60d2febc7d341d09d043d946ccbe9408c1537fa2c6753acf082640d4f05";

    #[test]
    fn the_servers_worked_example_verifies() {
        let key = TrustedKey::from_spki_base64(WORKED_KEY).expect("key");
        assert_eq!(key.key_id, "1fc61a322b8f633c");
        let checked = check(WORKED_ENVELOPE.as_bytes(), &[key], None, "0.1.0");
        assert_eq!(
            checked.verdict,
            Verdict::Install(Offer {
                version: "1.4.0".into(),
                path: "/updates/desktop/packages/1.4.0".into(),
                size: 36,
                sha256: SHA.into()
            })
        );
        assert_eq!(checked.remember.map(|a| a.sequence), Some(42));
    }

    fn reason(env: &[u8], keys: &[TrustedKey], accepted: Option<&Accepted>) -> Verdict {
        check(env, keys, accepted, "1.0.0").verdict
    }

    #[test]
    fn each_refusal_of_the_reference() {
        let k = TestKey::new(1);
        let other = TestKey::new(2);
        let keys = [k.trusted.clone()];
        let good = manifest(5, Some(("1.2.0", 36, SHA)));
        let r = |m: &[u8]| reason(&k.envelope(m), &keys, None);

        // The envelope's form.
        assert_eq!(reason(b"not json", &keys, None), Verdict::Refused("envelope"));
        assert_eq!(
            reason(br#"{"format":2,"keyId":"x","manifest":"","signature":""}"#, &keys, None),
            Verdict::Refused("envelope")
        );
        assert_eq!(
            reason(br#"{"format":1.0,"keyId":"x","manifest":"","signature":""}"#, &keys, None),
            Verdict::Refused("envelope")
        );
        assert_eq!(reason(br#"[1]"#, &keys, None), Verdict::Refused("envelope"));
        // Another key: the key id is not trusted; a trusted id with another key's signature does not verify.
        assert_eq!(reason(&other.envelope(&good), &keys, None), Verdict::Refused("unknown key"));
        let forged =
            String::from_utf8(other.envelope(&good)).unwrap().replace(&other.trusted.key_id, &k.trusted.key_id);
        assert_eq!(reason(forged.as_bytes(), &keys, None), Verdict::Refused("signature"));
        // A changed byte of the signed manifest.
        let env = String::from_utf8(k.envelope(&good)).unwrap();
        let v: serde_json::Value = serde_json::from_str(&env).unwrap();
        let mut bytes = STANDARD.decode(v["manifest"].as_str().unwrap()).unwrap();
        bytes[60] ^= 1;
        let changed = env.replace(v["manifest"].as_str().unwrap(), &STANDARD.encode(&bytes));
        assert_eq!(reason(changed.as_bytes(), &keys, None), Verdict::Refused("signature"));
        assert_eq!(
            reason(env.replace("\"signature\":\"", "\"signature\":\"AAAA").as_bytes(), &keys, None),
            Verdict::Refused("signature")
        );
        // Signed, but not a manifest of this product, platform or channel.
        let text = String::from_utf8(good.clone()).unwrap();
        assert_eq!(
            r(text.replace("yanki-desktop", "yanki-other").as_bytes()),
            Verdict::Refused("product, platform or channel")
        );
        assert_eq!(
            r(text.replace("windows-x64", "windows-arm64").as_bytes()),
            Verdict::Refused("product, platform or channel")
        );
        assert_eq!(r(text.replace("stable", "beta").as_bytes()), Verdict::Refused("product, platform or channel"));
        assert_eq!(
            r(text.replace("\"format\":1", "\"format\":1.0").as_bytes()),
            Verdict::Refused("product, platform or channel")
        );
        // A repeated key, also inside `package`.
        assert_eq!(
            r(text.replace("\"sequence\":\"5\"", "\"sequence\":\"5\",\"sequence\":\"9\"").as_bytes()),
            Verdict::Refused("repeated key")
        );
        assert_eq!(
            r(text.replace("\"size\":\"36\"", "\"size\":\"36\",\"size\":\"1\"").as_bytes()),
            Verdict::Refused("repeated key")
        );
        // The form.
        assert_eq!(r(b"[]"), Verdict::Refused("manifest form"));
        assert_eq!(r(b"{"), Verdict::Refused("manifest form"));
        for (from, to) in [
            ("\"sequence\":\"5\"", "\"sequence\":\"05\""),
            ("\"sequence\":\"5\"", "\"sequence\":\"0\""),
            ("\"sequence\":\"5\"", "\"sequence\":5"),
            ("\"sequence\":\"5\"", "\"sequence\":\"9223372036854775808\""),
            ("\"version\":\"1.2.0\"", "\"version\":\"1.2\""),
            ("\"version\":\"1.2.0\"", "\"version\":\"1.256.0\""),
            ("\"size\":\"36\"", "\"size\":\"0\""),
            ("\"size\":\"36\"", "\"size\":\"+36\""),
            ("packages/1.2.0", "packages/../1.2.0"),
            ("packages/1.2.0", "packages/1.3.0"),
            (SHA, &SHA.to_uppercase()),
            (",\"publishedAt\":\"2026-12-06T09:30:00.000Z\"", ""),
        ] {
            assert_eq!(r(text.replace(from, to).as_bytes()), Verdict::Refused("manifest form"), "{to}");
        }
        assert_eq!(r(&manifest(5, None)), Verdict::Nothing);
    }

    #[test]
    fn the_sequence_never_goes_back() {
        let k = TestKey::new(3);
        let keys = [k.trusted.clone()];
        let v12 = manifest(7, Some(("1.2.0", 36, SHA)));
        let first = check(&k.envelope(&v12), &keys, None, "1.0.0");
        assert!(matches!(first.verdict, Verdict::Install(_)));
        let accepted = first.remember.unwrap();
        // The same bytes again (the next look): accepted again.
        assert!(matches!(check(&k.envelope(&v12), &keys, Some(&accepted), "1.0.0").verdict, Verdict::Install(_)));
        // An older envelope replayed.
        let older = manifest(6, Some(("1.2.0", 36, SHA)));
        assert_eq!(check(&k.envelope(&older), &keys, Some(&accepted), "1.0.0").verdict, Verdict::Refused("sequence"));
        // Another manifest at the same sequence.
        let other = manifest(7, Some(("1.3.0", 36, SHA)));
        assert_eq!(check(&k.envelope(&other), &keys, Some(&accepted), "1.0.0").verdict, Verdict::Refused("sequence"));
        // A withdrawal (higher sequence, no offer): accepted, nothing to install; then the withdrawn release's
        // envelope is refused.
        let withdrawal = check(&k.envelope(&manifest(8, None)), &keys, Some(&accepted), "1.0.0");
        assert_eq!(withdrawal.verdict, Verdict::Nothing);
        let after = withdrawal.remember.unwrap();
        assert_eq!(check(&k.envelope(&v12), &keys, Some(&after), "1.0.0").verdict, Verdict::Refused("sequence"));
    }

    #[test]
    fn only_a_newer_version_is_installed() {
        let k = TestKey::new(4);
        let keys = [k.trusted.clone()];
        let m = manifest(1, Some(("1.10.0", 36, SHA)));
        assert!(matches!(check(&k.envelope(&m), &keys, None, "1.9.255").verdict, Verdict::Install(_)));
        assert_eq!(check(&k.envelope(&m), &keys, None, "1.10.0").verdict, Verdict::Nothing);
        assert_eq!(check(&k.envelope(&m), &keys, None, "2.0.0").verdict, Verdict::Nothing);
        assert_eq!(check(&k.envelope(&m), &keys, None, "not a version").verdict, Verdict::Nothing);
    }

    #[test]
    fn keys_in_another_form_are_not_trusted() {
        assert!(TrustedKey::from_spki_base64("AAAA").is_none());
        let compressed = {
            let mut der = STANDARD.decode(WORKED_KEY).unwrap();
            der.truncate(60);
            der
        };
        assert!(TrustedKey::from_spki(&compressed).is_none());
        // White space inside the base64 is ignored, as in .NET.
        let spaced = format!("{} {}", &WORKED_KEY[..20], &WORKED_KEY[20..]);
        assert_eq!(TrustedKey::from_spki_base64(&spaced).map(|k| k.key_id), Some("1fc61a322b8f633c".into()));
    }
}
