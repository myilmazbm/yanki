using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.Core.Text;
using Yanki.Core.Users;
using Yanki.Data.Users;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Users;

/// <summary>
/// The directory at the size the product is built for (50,000 users; docs/m3-plan.md T7). Runs only with
/// <c>YANKI_BENCH=1</c> and prints its numbers: the actual plan and time of each statement (resolve of 200 ids, the
/// probe, the reload), the in-memory search per keystroke, and for comparison the SQL a server-side prefix search
/// would need without a name index. Diagnostic: the machine is shared.
/// </summary>
public sealed partial class UserDirectoryBenchmark(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Users = 50_000;
    private const int Runs = 30;

    private static readonly string[] FirstNames =
    [
        "Ahmet", "Ayşe", "Mehmet", "Fatma", "Mustafa", "Emine", "Ali", "Hatice", "Hüseyin", "Zeynep", "Hasan", "Elif",
        "İbrahim", "Özlem", "İsmail", "Şükrü", "Çağla", "Gülşen", "Ömer", "Ümit", "Ilgın", "Işıl", "Doğan", "Ebru", "Cem",
        "Deniz", "Burak", "Selin", "Kerem", "Merve", "Oğuz", "Pınar", "Serkan", "Tuğba", "Volkan", "Yasemin", "Barış",
        "Gökhan", "Sevgi", "Can", "Carol", "John", "Maria", "Ivan", "Anna", "Peter", "Lena", "Murat", "Nur", "Kübra",
    ];

    private static readonly string[] LastNames =
    [
        "Yılmaz", "Kaya", "Demir", "Şahin", "Çelik", "Yıldız", "Yıldırım", "Öztürk", "Aydın", "Özdemir", "Arslan", "Doğan",
        "Kılıç", "Aslan", "Çetin", "Kara", "Koç", "Kurt", "Özkan", "Şimşek", "Polat", "Korkmaz", "Erdoğan", "Güneş",
        "Akın", "Aksoy", "Uçar", "Ünal", "Işık", "İnce", "Bulut", "Tekin", "Ateş", "Smith", "Müller", "Rossi", "Novak",
    ];

    private static readonly string[] Titles =
    [
        "Kıdemli Yazılım Geliştirme Uzmanı", "Bilgi Teknolojileri Altyapı Müdürü", "Satış Operasyonları Uzmanı",
        "İnsan Kaynakları İş Ortağı", "Senior Financial Reporting Analyst", "Müşteri Deneyimi Takım Lideri",
    ];

    private static readonly string[] Departments =
    [
        "Bilgi Teknolojileri Genel Müdür Yardımcılığı", "Kurumsal Satış ve Pazarlama Direktörlüğü",
        "İnsan Kaynakları ve Organizasyonel Gelişim", "Finans ve Mali İşler Direktörlüğü", "Müşteri Hizmetleri Operasyonları",
    ];

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    [RequiresSqlServerFact]
    public async Task Directory_statements_and_search_at_50000_users()
    {
        if (!Enabled)
        {
            return;
        }

        CancellationToken ct = CancellationToken.None;
        var random = new Random(7);
        var rows = new List<UserDirectorySql.Row>(Users);
        for (int i = 0; i < Users; i++)
        {
            string first = FirstNames[random.Next(FirstNames.Length)];
            string last = LastNames[random.Next(LastNames.Length)];
            string upn = string.Create(CultureInfo.InvariantCulture, $"{NameFolding.Fold(first)}.{NameFolding.Fold(last)}{i}@corp.example");
            byte state = random.Next(100) < 5 ? (byte)1 : (byte)0; // 5 % disabled
            bool synced = random.Next(100) < 90;

            // A directory-synced row is as wide as the sync writes it: mail, objectSid, objectGUID, title, department.
            rows.Add(new UserDirectorySql.Row(
                Guid.CreateVersion7(),
                $"{first} {last}",
                synced ? upn : null,
                state,
                Email: synced ? upn : null,
                Sid: synced ? string.Create(CultureInfo.InvariantCulture, $"S-1-5-21-{random.Next(1_000_000_000, int.MaxValue)}-{random.Next(1_000_000_000, int.MaxValue)}-{random.Next(1_000_000_000, int.MaxValue)}-{1000 + i}") : null,
                ExternalId: synced ? Guid.NewGuid().ToString("D") : null,
                Title: Titles[random.Next(Titles.Length)],
                Department: Departments[random.Next(Departments.Length)]));
        }

        await UserDirectorySql.InsertAsync(fixture, rows, ct);
        await UserDirectorySql.ExecuteAsync(fixture, "UPDATE STATISTICS dbo.users WITH FULLSCAN;", ct);
        output.WriteLine($"users: {await fixture.ScalarAsync<long>("SELECT COUNT_BIG(*) FROM dbo.users", ct)}, " +
            $"pages: {await fixture.ScalarAsync<long>("SELECT SUM(used_page_count) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('dbo.users') AND index_id = 1", ct)}");

        // Resolve ids as a screen asks for them: scattered over the table, not neighbours on a few pages.
        string ids = "[" + string.Join(',', rows.OrderBy(_ => random.Next()).Take(200).Select(r => $"\"{r.Id:D}\"")) + "]";
        await MeasureAsync("resolve 200 ids", """
            SELECT u.id, u.display_name, u.upn, u.state
            FROM OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j
            JOIN dbo.users AS u ON u.id = j.id;
            """, ct, new SqlParameter("@ids", ids));
        await MeasureAsync("probe", SqlUserDirectory.ProbeSql, ct);
        await MeasureAsync(
            "for comparison: the earlier linear probe (cancels changes made together)",
            "SELECT COUNT_BIG(*), CHECKSUM_AGG(BINARY_CHECKSUM(id, display_name, upn, state)) FROM dbo.users;",
            ct);
        await MeasureAsync("reload rows", "SELECT id, display_name, upn FROM dbo.users WHERE state = 0;", ct);
        await MeasureAsync("for comparison: SQL prefix search without a name index", """
            SELECT TOP (20) id, display_name, upn FROM dbo.users
            WHERE state = 0 AND (display_name LIKE @p OR upn LIKE @p)
            ORDER BY display_name, id;
            """, ct, new SqlParameter("@p", "meh%"));

        // The directory itself: the first search loads, later ones answer from memory until the probe interval.
        SqlUserDirectory directory = fixture.Resolve<SqlUserDirectory>();
        long started = Stopwatch.GetTimestamp();
        await directory.SearchAsync("a", 20, ct);
        output.WriteLine($"first search (load + build): {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
        var probes = new double[Runs];
        for (int i = 0; i < Runs; i++)
        {
            fixture.Clock.Advance(SqlUserDirectory.ProbeInterval);
            started = Stopwatch.GetTimestamp();
            await directory.SearchAsync("a", 20, ct);
            probes[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        output.WriteLine($"search with a due probe (unchanged): {Summary(probes)}");

        DirectoryUserRecord[] active = [.. rows.Where(r => r.State == 0).Select(r => new DirectoryUserRecord(r.Id, r.DisplayName, r.Upn, true))];
        var builds = new double[5];
        for (int i = 0; i < builds.Length; i++)
        {
            started = Stopwatch.GetTimestamp();
            UserDirectoryIndex.Build(active);
            builds[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        output.WriteLine($"index build in memory ({active.Length} active users, warm): {Summary(builds)}");
        int changed = 0;
        var reloads = new double[5];
        for (int i = 0; i < reloads.Length; i++)
        {
            await UserDirectorySql.ExecuteAsync(fixture, "UPDATE dbo.users SET display_name = display_name + N'x' WHERE id = @id;", ct, new SqlParameter("@id", rows[changed++].Id));
            fixture.Clock.Advance(SqlUserDirectory.ProbeInterval);
            started = Stopwatch.GetTimestamp();
            await directory.SearchAsync("a", 20, ct);
            reloads[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        output.WriteLine($"search with a due probe after a change (probe + reload + build): {Summary(reloads)}");

        string[] keystrokes = [.. rows.Take(2000).SelectMany(r => Prefixes(NameFolding.Fold(r.DisplayName))).Concat(["a", "m", "c", "s", "i"])];
        var times = new double[keystrokes.Length];
        int found = 0;
        for (int i = 0; i < keystrokes.Length; i++)
        {
            started = Stopwatch.GetTimestamp();
            IReadOnlyList<DirectoryUserRecord> result = await directory.SearchAsync(keystrokes[i], 20, ct);
            times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            found += result.Count;
        }

        output.WriteLine($"search per keystroke from memory ({keystrokes.Length} prefixes of 1-6 chars, limit 20, {found} users returned): {Summary(times)}");
        Assert.True(found > 0);
    }

    private static IEnumerable<string> Prefixes(string folded)
    {
        for (int length = 1; length <= Math.Min(6, folded.Length); length++)
        {
            yield return folded[..length];
        }
    }

    private async Task MeasureAsync(string name, string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        string plan = string.Empty;
        await using (var command = new SqlCommand("SET STATISTICS XML ON;\n" + sql + "\nSET STATISTICS XML OFF;", connection))
        {
            command.Parameters.AddRange(parameters.Select(p => ((ICloneable)p).Clone()).Cast<SqlParameter>().ToArray());
            await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
            do
            {
                while (await reader.ReadAsync(ct))
                {
                    if (reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal))
                    {
                        plan += reader.GetString(0);
                    }
                }
            }
            while (await reader.NextResultAsync(ct));
        }

        var times = new double[Runs];
        for (int i = 0; i < Runs; i++)
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.AddRange(parameters.Select(p => ((ICloneable)p).Clone()).Cast<SqlParameter>().ToArray());
            long started = Stopwatch.GetTimestamp();
            await using (SqlDataReader reader = await command.ExecuteReaderAsync(ct))
            {
                do
                {
                    while (await reader.ReadAsync(ct))
                    {
                    }
                }
                while (await reader.NextResultAsync(ct));
            }

            times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        output.WriteLine($"{name}: {Summary(times)}");
        output.WriteLine($"  plan: {Operators(plan)}");
    }

    private static string Operators(string plan)
    {
        var text = new StringBuilder();
        foreach (Match op in RelOp().Matches(plan))
        {
            string actual = ActualRows().Match(plan, op.Index) is { Success: true } rows ? rows.Groups[1].Value : "?";
            text.Append(text.Length == 0 ? string.Empty : " | ")
                .Append(PhysicalOp().Match(op.Value).Groups[1].Value).Append(" (est ").Append(EstimateRows().Match(op.Value).Groups[1].Value).Append(", actual ").Append(actual).Append(')');
        }

        foreach (Match index in IndexName().Matches(plan))
        {
            text.Append(" ; ").Append(index.Groups[1].Value);
        }

        long reads = LogicalReads().Matches(plan).Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        text.Append(" ; logical reads ").Append(reads.ToString(CultureInfo.InvariantCulture));

        return text.ToString();
    }

    private static string Summary(double[] values)
    {
        double[] sorted = [.. values.Order()];
        double At(double q) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(q * sorted.Length) - 1)];
        return string.Create(CultureInfo.InvariantCulture, $"p50 {At(0.50):F3} ms, p99 {At(0.99):F3} ms, max {sorted[^1]:F3} ms (n={values.Length})");
    }

    [GeneratedRegex("""<RelOp\s[^>]*>""", RegexOptions.CultureInvariant)]
    private static partial Regex RelOp();

    [GeneratedRegex("""\sPhysicalOp="([^"]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalOp();

    [GeneratedRegex("""\sEstimateRows="([^"]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex EstimateRows();

    [GeneratedRegex("""ActualRows="(\d+)""", RegexOptions.CultureInvariant)]
    private static partial Regex ActualRows();

    [GeneratedRegex("""ActualLogicalReads="(\d+)""", RegexOptions.CultureInvariant)]
    private static partial Regex LogicalReads();

    [GeneratedRegex("""<Object [^>]*Index="([^"]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex IndexName();
}
