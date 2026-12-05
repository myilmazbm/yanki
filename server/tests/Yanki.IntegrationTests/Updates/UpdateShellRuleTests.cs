using System.Text;
using Microsoft.Extensions.Time.Testing;
using Yanki.Data.Updates;
using Yanki.Server.Cli.Updates;

using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// The shell's rule against what <c>yanki updates sign</c> produces (docs/protocol.md "Güncellemeler (M4; T5, T6)"),
/// through <see cref="ReferenceShellVerifier"/>: what installs, and every refusal the rule promises. No database: the
/// manifest route serves the stored bytes unchanged (pinned by <see cref="UpdateRouteTests"/>).
/// </summary>
public sealed class UpdateShellRuleTests(ITestOutputHelper output)
{
    private static readonly DateTime PublishedAt = new(2026, 12, 6, 9, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void The_shell_installs_only_what_the_key_signed_in_order()
    {
        using var key = new InMemoryUpdateKey();
        using var other = new InMemoryUpdateKey();
        var shell = new ReferenceShellVerifier(new Dictionary<string, byte[]> { [key.KeyId] = key.SubjectPublicKeyInfo }, "1.3.0");

        string offer140 = Route(key, 42, Offer("1.4.0"));
        ShellVerdict install = shell.Check(offer140);
        Assert.Equal(("install", "1.4.0", "/updates/desktop/packages/1.4.0", 4_096L), (install.Kind, install.Version, install.Path, install.Size));

        // One changed byte of the manifest or of the signature; another key under its own id or under the trusted id.
        Assert.Equal("signature", shell.Check(Tamper(offer140, "manifest")).Reason);
        Assert.Equal("signature", shell.Check(Tamper(offer140, "signature")).Reason);
        Assert.Equal("unknown key", shell.Check(Route(other, 50, Offer("9.0.0"))).Reason);
        Assert.Equal("signature", shell.Check(Route(other, 50, Offer("9.0.0")).Replace(other.KeyId, key.KeyId, StringComparison.Ordinal)).Reason);

        // Order: a lower sequence, and the same sequence with other bytes, are refused; the same envelope again is not.
        Assert.Equal("sequence", shell.Check(Route(key, 41, Offer("1.5.0"))).Reason);
        Assert.Equal("sequence", shell.Check(Route(key, 42, Offer("1.5.0"))).Reason);
        Assert.Equal("install", shell.Check(offer140).Kind);

        // A withdrawal is a higher signed envelope; once seen, the withdrawn release's envelope is a replay and is refused.
        Assert.Same(ShellVerdict.Nothing, shell.Check(Route(key, 43, offer: null)));
        Assert.Equal("sequence", shell.Check(offer140).Reason);

        // A valid, signed, newer envelope offering an older version installs nothing.
        Assert.Same(ShellVerdict.Nothing, shell.Check(Route(key, 44, Offer("1.3.0"))));
        Assert.Same(ShellVerdict.Nothing, shell.Check(Route(key, 45, Offer("1.2.9"))));
        Assert.Equal(45L, shell.Accepted!.Value.Sequence);
    }

    [Fact]
    public void Bytes_that_verify_but_could_parse_two_ways_are_refused_by_both_sides()
    {
        // Suppose the key holder were made to sign a manifest with "version" twice. The shell refuses it after the signature
        // check; the node's publish never stores it in the first place (only the canonical form is accepted).
        using var key = new InMemoryUpdateKey();
        string canonical = Encoding.UTF8.GetString(new UpdateManifest(7, Offer("1.4.0")).ToBytes());
        byte[] twoVersions = Encoding.UTF8.GetBytes(canonical.Replace("\"version\":\"1.4.0\"", "\"version\":\"1.4.0\",\"version\":\"9.9.9\"", StringComparison.Ordinal));
        var file = new UpdateEnvelopeFile(key.KeyId, twoVersions, key.Sign(twoVersions), key.SubjectPublicKeyInfo);

        var shell = new ReferenceShellVerifier(new Dictionary<string, byte[]> { [key.KeyId] = key.SubjectPublicKeyInfo }, "1.0.0");
        Assert.Equal("repeated key", shell.Check(Json(file)).Reason);
        Assert.False(file.TryVerify(out _, out _));

        // Whitespace or a reordered key is refused by the node as well, though a shell would read the same values.
        byte[] spaced = Encoding.UTF8.GetBytes(canonical.Replace(",", ", ", StringComparison.Ordinal));
        Assert.False(new UpdateEnvelopeFile(key.KeyId, spaced, key.Sign(spaced), key.SubjectPublicKeyInfo).TryVerify(out _, out _));
    }

    [Fact]
    public void Signed_bytes_outside_the_protocol_form_are_refused_not_thrown_on()
    {
        // Suppose the key holder were made to sign bytes the node's publish would never store: the shell still refuses them,
        // before it remembers their sequence, and never fails on them.
        using var key = new InMemoryUpdateKey();
        var shell = new ReferenceShellVerifier(new Dictionary<string, byte[]> { [key.KeyId] = key.SubjectPublicKeyInfo }, "1.0.0");
        string canonical = Encoding.UTF8.GetString(new UpdateManifest(7, Offer("1.4.0")).ToBytes());
        string packageObject = canonical[canonical.IndexOf(",\"package\":", StringComparison.Ordinal)..canonical.IndexOf(",\"publishedAt\"", StringComparison.Ordinal)];

        string[] malformed =
        [
            canonical.Replace(packageObject, string.Empty, StringComparison.Ordinal),
            canonical.Replace("\"sequence\":\"7\"", "\"sequence\":\"007\"", StringComparison.Ordinal),
            canonical.Replace("\"/updates/desktop/packages/1.4.0\"", "\"//other.example/updates/desktop/packages/1.4.0\"", StringComparison.Ordinal),
            canonical.Replace("\"version\":\"1.4.0\"", "\"version\":\"1.04.0\"", StringComparison.Ordinal),
            "[1]",
        ];

        foreach (string text in malformed)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            Assert.Equal("manifest form", shell.Check(Json(new UpdateEnvelopeFile(key.KeyId, bytes, key.Sign(bytes), key.SubjectPublicKeyInfo))).Reason);
        }

        Assert.Null(shell.Accepted);
        Assert.Equal("envelope", shell.Check("{\"format\":1,\"keyId\":7}").Reason);
        Assert.Equal("install", shell.Check(Route(key, 7, Offer("1.4.0"))).Kind);
    }

    [Fact]
    public async Task Worked_example_for_the_shell()
    {
        // The exact text of an envelope file and its manifest, signed by a key made for this run (the report quotes one).
        using var key = new InMemoryUpdateKey();
        string folder = Path.Combine(Path.GetTempPath(), "yanki-updates-example-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string package = Path.Combine(folder, "package.bin");
            await File.WriteAllBytesAsync(package, Encoding.ASCII.GetBytes("not an installer, an example package"));
            string envelope = Path.Combine(folder, "envelope.json");
            var clock = new FakeTimeProvider(new DateTimeOffset(PublishedAt));
            int code = await Yanki.Server.Cli.UpdatesCommand.SignAsync(
                new Yanki.Server.Cli.UpdatesCommand.SignRequest("42", "1.4.0", package, null, false, envelope),
                key.Borrow,
                clock,
                TextWriter.Null,
                TextWriter.Null,
                CancellationToken.None);
            Assert.Equal(0, code);

            Assert.True(UpdateEnvelopeFile.TryRead(await File.ReadAllBytesAsync(envelope), out UpdateEnvelopeFile? file, out _));
            Assert.True(file.TryVerify(out UpdateManifest? manifest, out _));
            Assert.Equal(42, manifest.Sequence);
            output.WriteLine("envelope file: " + (await File.ReadAllTextAsync(envelope)).TrimEnd());
            output.WriteLine("manifest bytes (UTF-8): " + Encoding.UTF8.GetString(file.Manifest));
            output.WriteLine("route answer: " + UpdateKit.RouteJson(envelope));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static ReleaseDescription Offer(string version)
    {
        Assert.True(DesktopVersion.TryParse(version, out DesktopVersion parsed));
        return new ReleaseDescription(parsed, 4_096, new byte[32], PublishedAt);
    }

    private static string Route(InMemoryUpdateKey key, long sequence, ReleaseDescription? offer) =>
        Json(UpdateEnvelopeFile.Sign(key.Borrow(), new UpdateManifest(sequence, offer)));

    private static string Json(UpdateEnvelopeFile file) =>
        $$"""{"format":1,"keyId":"{{file.KeyId}}","manifest":"{{Convert.ToBase64String(file.Manifest)}}","signature":"{{Convert.ToBase64String(file.Signature)}}"}""";

    /// <summary>The same route answer with one bit of one decoded field flipped.</summary>
    private static string Tamper(string route, string field)
    {
        using var document = System.Text.Json.JsonDocument.Parse(route);
        string original = document.RootElement.GetProperty(field).GetString()!;
        byte[] bytes = Convert.FromBase64String(original);
        bytes[bytes.Length / 2] ^= 0x01;
        return route.Replace(original, Convert.ToBase64String(bytes), StringComparison.Ordinal);
    }
}
