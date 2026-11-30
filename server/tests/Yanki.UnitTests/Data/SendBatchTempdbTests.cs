using System.Reflection;
using System.Text.RegularExpressions;
using Yanki.Data.Chat;

namespace Yanki.UnitTests.Data;

/// <summary>
/// The message append batch creates no tempdb object (finding 3 of docs/m2-measurements.md): a table variable or a
/// temporary table in it is created and dropped on every send, and under load the sends then queue on tempdb's
/// allocation metadata while one of them holds the conversation row lock. Functional tests cannot see that; this pins it.
/// </summary>
public sealed partial class SendBatchTempdbTests
{
    [Fact]
    public void The_append_batch_declares_no_table_variable_and_no_temporary_table()
    {
        string sql = (string)typeof(SqlChatMessageWriter)
            .GetField("AppendSql", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetRawConstantValue()!;

        Assert.Contains("UPDATE dbo.conversations", sql, StringComparison.Ordinal);
        Assert.DoesNotMatch(TableVariable(), sql);
        Assert.DoesNotContain("#", sql, StringComparison.Ordinal);
        Assert.DoesNotMatch(OutputInto(), sql);
    }

    [GeneratedRegex(@"DECLARE\s+@\w+\s+(AS\s+)?TABLE", RegexOptions.IgnoreCase)]
    private static partial Regex TableVariable();

    [GeneratedRegex(@"OUTPUT\b[^;]*\bINTO\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutputInto();
}
