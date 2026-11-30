using System.Reflection;
using System.Text.RegularExpressions;
using Yanki.Data.Chat;

namespace Yanki.UnitTests.Data;

/// <summary>
/// No batch that runs per message creates a tempdb object (finding 3 of docs/m2-measurements.md; docs/m3-plan.md §3,
/// after T16): a table variable or a temporary table in it is created and dropped on every request, and under load the
/// requests then queue on tempdb's allocation metadata while one of them holds the conversation row lock. Functional
/// tests cannot see that; this pins it for every shape of the send, the edit, the reaction, the delete and the read
/// cursor.
/// </summary>
public sealed partial class SendBatchTempdbTests
{
    public static TheoryData<string> Batches()
    {
        var batches = new TheoryData<string>();
        string[] shapes = (string[])Field(typeof(SqlChatMessageWriter), "AppendSqlByShape");
        for (int i = 0; i < shapes.Length; i++)
        {
            batches.Add($"append shape {i}");
        }

        batches.Add("edit");
        batches.Add("react");
        batches.Add("delete");
        batches.Add("mark read");
        return batches;
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public void The_per_message_batch_declares_no_table_variable_and_no_temporary_table(string batch)
    {
        string sql = batch switch
        {
            "edit" => (string)Field(typeof(SqlChatMessageWriter), "EditSql"),
            "react" => (string)Field(typeof(SqlChatMessageWriter), "ReactSql"),
            "delete" => (string)Field(typeof(SqlChatMessageWriter), "DeleteSql"),
            "mark read" => (string)Field(typeof(SqlReadCursorWriter), "MarkReadSql"),
            _ => ((string[])Field(typeof(SqlChatMessageWriter), "AppendSqlByShape"))[int.Parse(batch["append shape ".Length..], System.Globalization.CultureInfo.InvariantCulture)],
        };

        Assert.Contains("UPDATE", sql, StringComparison.Ordinal);
        Assert.DoesNotMatch(TableVariable(), sql);
        Assert.DoesNotContain("#", sql, StringComparison.Ordinal);
        Assert.DoesNotMatch(OutputInto(), sql);
    }

    private static object Field(Type type, string name)
    {
        FieldInfo field = type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;
        return field.IsLiteral ? field.GetRawConstantValue()! : field.GetValue(null)!;
    }

    // Any table variable of a DECLARE list (also after other variables): "@name TABLE (" or "@name AS TABLE (".
    [GeneratedRegex(@"@\w+\s+(AS\s+)?TABLE\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex TableVariable();

    [GeneratedRegex(@"OUTPUT\b[^;]*\bINTO\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutputInto();
}
