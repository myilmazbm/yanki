using System.Reflection;
using System.Text;
using Yanki.Core.Configuration;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The reaction emoji set (docs/protocol.md "Reaksiyon (T3)", P11): <c>api/emoji/emoji-15.1.txt</c> is embedded in
/// Yanki.Core and is the same file, byte for byte, that the TypeScript side reads; it holds every fully-qualified
/// sequence of Unicode Emoji 15.1 and nothing else.
/// </summary>
public sealed class EmojiSetTests
{
    private const string ResourceName = "Yanki.Core.Emoji.emoji-15.1.txt";

    private static readonly string FilePath = Path.Combine(
        Path.GetDirectoryName(Path.GetDirectoryName(Realtime.WsFixture.Directory)!)!, "emoji", "emoji-15.1.txt");

    [Fact]
    public void EmbeddedResourceIsTheRepositoryFile()
    {
        byte[] embedded = ReadEmbedded();
        Assert.True(File.Exists(FilePath), $"Missing {FilePath}.");
        Assert.Equal(File.ReadAllBytes(FilePath), embedded);
    }

    [Fact]
    public void SetHoldsTheFullyQualifiedSequences()
    {
        string text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetString(ReadEmbedded());
        Assert.DoesNotContain('\r', text);
        string[] emoji = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("# ", StringComparison.Ordinal))
            .ToArray();
        var set = new HashSet<string>(emoji, StringComparer.Ordinal);

        Assert.Equal(3773, emoji.Length);
        Assert.Equal(emoji.Length, set.Count);
        Assert.Contains("\U0001F44D", set);                   // thumbs up
        Assert.Contains("\U0001F44D\U0001F3FD", set);         // with a skin tone
        Assert.Contains("\u2764\uFE0F", set);                 // red heart, fully-qualified
        Assert.DoesNotContain("\u2764", set);                 // unqualified
        Assert.DoesNotContain("\U0001F3FB", set);             // a skin tone alone is a component
        Assert.Contains("\U0001F34B\u200D\U0001F7E9", set);   // lime, new in 15.1
    }

    private static byte[] ReadEmbedded()
    {
        Assembly core = typeof(ChatOptions).Assembly;
        using Stream? stream = core.GetManifestResourceStream(ResourceName);
        Assert.NotNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
