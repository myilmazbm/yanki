using Yanki.Core.Data;
using Yanki.Core.Text;
using Yanki.Core.Users;

namespace Yanki.UnitTests.Users;

/// <summary>
/// The directory search over the in-memory index (docs/protocol.md "Kullanıcı dizini"): matching by the folded prefix
/// of the display name or the UPN, and the result order (folded display name, ordinal; ties by the canonical id string).
/// The folding itself is <c>NameFolding</c>'s, pinned by <c>ChatMessageParityTests</c>.
/// </summary>
public sealed class UserDirectoryIndexTests
{
    private static readonly DirectoryUserRecord Cagla = User("00000000-0000-7000-8000-000000000001", "Çağla Şen", "cagla.sen@corp.example");
    private static readonly DirectoryUserRecord Carol = User("00000000-0000-7000-8000-000000000002", "Carol Demir", "carol@corp.example");
    private static readonly DirectoryUserRecord Isil = User("00000000-0000-7000-8000-000000000003", "IŞIL Yılmaz", null);
    private static readonly DirectoryUserRecord Ilker = User("00000000-0000-7000-8000-000000000004", "İlker Öz", "ilker@corp.example");

    // "i̇" written decomposed (U+0069 U+0307), as JavaScript lower-cases "İ".
    private static readonly DirectoryUserRecord Idil = User("00000000-0000-7000-8000-000000000005", "i̇dil Ak", null);

    // Found only by the UPN, and sorted by its display name.
    private static readonly DirectoryUserRecord Zafer = User("00000000-0000-7000-8000-000000000006", "Zafer Kaya", "ca.zafer@corp.example");
    private static readonly DirectoryUserRecord Ahmet = User("00000000-0000-7000-8000-000000000007", "Ahmet Can", "cahmet@corp.example");

    // Same folded name: the canonical id string decides ("0000000a" < "0000000b").
    private static readonly DirectoryUserRecord TwinB = User("00000000-0000-7000-8000-00000000000b", "Twin", null);
    private static readonly DirectoryUserRecord TwinA = User("00000000-0000-7000-8000-00000000000a", "TWİN", null);

    private static readonly UserDirectoryIndex Index = UserDirectoryIndex.Build([Zafer, Carol, Isil, TwinB, Cagla, Idil, Ilker, Ahmet, TwinA]);

    [Theory]
    [InlineData("ca", new[] { 7, 1, 2, 6 })] // ahmet (UPN), cagla, carol, zafer (UPN): by folded display name
    [InlineData("ÇAĞL", new[] { 1 })]
    [InlineData("cagla.s", new[] { 1 })] // the UPN
    [InlineData("ışıl", new[] { 3 })] // "IŞIL": I lower-cases to i, ş and ı fold
    [InlineData("ilker", new[] { 4 })] // "İ" folds to i
    [InlineData("idil", new[] { 5 })] // "i̇" folds to i
    [InlineData("twin", new[] { 10, 11 })] // tie: the id string
    [InlineData("x", new int[0])]
    public void Search_matches_the_folded_prefix_and_orders_by_the_folded_display_name(string query, int[] expected)
    {
        IReadOnlyList<DirectoryUserRecord> found = Index.Search(NameFolding.Fold(query), 50);

        Assert.Equal(expected, found.Select(u => (int)(u.Id.ToByteArray()[15])));
    }

    [Fact]
    public void The_limit_keeps_the_first_users_of_the_order_across_both_matches()
    {
        Assert.Equal([Ahmet, Cagla], Index.Search("ca", 2));
        Assert.Equal([Ahmet], Index.Search("ca", 1));
    }

    [Fact]
    public void A_user_matching_by_name_and_upn_appears_once()
    {
        Assert.Equal([Carol], Index.Search("carol", 50));
    }

    private static DirectoryUserRecord User(string id, string name, string? upn) => new(Guid.Parse(id), name, upn, Active: true);
}
