using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>One input row of the loss-audit digest: a visible message, its canonical id and its current rev.</summary>
internal readonly record struct AuditRow(long Seq, string Id, long Rev);

/// <summary>
/// The loss-audit digest (docs/protocol.md "Kayıp denetimi özeti (T12)") and the <c>{{audit:conv:user:from:to}}</c>
/// producer that computes it from the seed alone. Tested against the shared vectors of
/// <c>api/fixtures/audit/digest_vectors.json</c>.
/// </summary>
internal static class FlowAudit
{
    /// <summary>One <c>"&lt;seq&gt;:&lt;id&gt;:&lt;rev&gt;\n"</c> line per row, in the given order; empty for no rows.</summary>
    public static string Text(IEnumerable<AuditRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var text = new StringBuilder();
        foreach (AuditRow row in rows)
        {
            text.Append(CultureInfo.InvariantCulture, $"{row.Seq}:{row.Id}:{row.Rev}\n");
        }

        return text.ToString();
    }

    /// <summary>Lowercase hex SHA-256 over the UTF-8 bytes of <paramref name="text"/>.</summary>
    public static string Digest(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public static string Digest(IEnumerable<AuditRow> rows) => Digest(Text(rows));

    /// <summary>
    /// The rows the seed gives <paramref name="user"/> in <paramref name="conversation"/> for
    /// <c>fromSeq..min(toSeq, seeded count)</c>, from the user's <c>visibleFromSeq</c> on. Revs per conversation
    /// follow the seed order (messages take none; then reactions, edits, deleted, each the next rev); a message
    /// carries the rev of the last change applied to it, 0 when none.
    /// </summary>
    public static IReadOnlyList<AuditRow> SeedRows(
        FlowSeed seed, IReadOnlyDictionary<(string Conversation, long Seq), Guid> messages, string conversation, string user, long fromSeq, long toSeq)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(messages);
        FlowSeedConversation c = seed.Conversations.Single(x => x.Name == conversation);
        FlowSeedMember member = c.Members.Single(m => m.User == user);

        var revs = new Dictionary<long, long>();
        long rev = 0;
        foreach (long seq in c.Reactions.Select(r => r.Seq).Concat(c.Edits.Select(e => e.Seq)).Concat(c.Deleted))
        {
            revs[seq] = ++rev;
        }

        long first = Math.Max(fromSeq, member.VisibleFromSeq ?? 1);
        long last = Math.Min(toSeq, c.MessageCount);
        var rows = new List<AuditRow>();
        for (long seq = first; seq <= last; seq++)
        {
            rows.Add(new AuditRow(seq, messages[(conversation, seq)].ToString("D"), revs.GetValueOrDefault(seq)));
        }

        return rows;
    }

    /// <summary>The value of <c>{{audit:conv:user:from:to}}</c> in <paramref name="world"/>.</summary>
    public static string Produce(FlowWorld world, string conversation, string user, long fromSeq, long toSeq)
    {
        ArgumentNullException.ThrowIfNull(world);
        return Digest(SeedRows(world.Seed, world.Messages, conversation, user, fromSeq, toSeq));
    }
}
