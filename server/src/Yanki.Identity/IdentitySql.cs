using System.Data;
using Microsoft.Data.SqlClient;

namespace Yanki.Identity;

/// <summary>
/// SQL helpers every area of the module shares: every timestamp column the module writes is
/// <c>datetime2(3)</c>, so times are truncated to the millisecond before they are written or compared.
/// </summary>
internal static class IdentitySql
{
    /// <summary>The current UTC time truncated to what <c>datetime2(3)</c> stores.</summary>
    public static DateTime Now(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return Truncate(timeProvider.GetUtcNow());
    }

    /// <summary>Truncates to the millisecond, the precision of every <c>datetime2(3)</c> column.</summary>
    public static DateTime Truncate(DateTimeOffset value)
    {
        long ticks = value.UtcTicks;
        return new DateTime(ticks - (ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    /// <summary>Adds a <c>datetime2(3)</c> parameter.</summary>
    public static void AddTimestamp(SqlCommand command, string name, DateTime value)
    {
        ArgumentNullException.ThrowIfNull(command);
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
