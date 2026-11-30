using System.Collections.Frozen;
using System.Text;

namespace Yanki.Core.Text;

/// <summary>
/// The standard reaction emoji set (K8, P11; docs/protocol.md "Reaksiyon (T3)"): every fully-qualified sequence of
/// Unicode Emoji 15.1, read from <c>api/emoji/emoji-15.1.txt</c> embedded in this assembly (the same bytes the TypeScript
/// side reads). One home for the hub's frame check of <c>AddReaction</c>/<c>RemoveReaction</c> (m3-hub) and the reaction
/// detail's <c>emoji</c> check (m3-chat): membership is ordinal, code point for code point; nothing is normalized.
/// Loaded once, on first use; thread-safe.
/// </summary>
public static class EmojiSet
{
    /// <summary>The embedded resource's name.</summary>
    public const string ResourceName = "Yanki.Core.Emoji.emoji-15.1.txt";

    private static readonly Lazy<FrozenSet<string>> Set = new(Load);

    /// <summary>Whether <paramref name="emoji"/> is exactly one member of the set.</summary>
    public static bool Contains(string? emoji) => emoji is { Length: > 0 } && Set.Value.Contains(emoji);

    /// <summary>Number of sequences in the set.</summary>
    public static int Count => Set.Value.Count;

    /// <summary>The longest sequence in UTF-16 units (the reaction summary's worst case, <c>Yanki.Core.Conversations.MessageStateSize</c>).</summary>
    public static int MaxLength => LongestLength.Value;

    private static readonly Lazy<int> LongestLength = new(static () => Set.Value.Max(static e => e.Length));

    private static FrozenSet<string> Load()
    {
        using Stream stream = typeof(EmojiSet).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded emoji set {ResourceName} is missing.");
        using var reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
        var emoji = new List<string>(4_096);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && !line.StartsWith("# ", StringComparison.Ordinal))
            {
                emoji.Add(line);
            }
        }

        return emoji.ToFrozenSet(StringComparer.Ordinal);
    }
}
