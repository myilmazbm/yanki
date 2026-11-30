using System.Buffers;
using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Yanki.Data.Operations;

/// <summary>
/// Builds the <c>nvarchar(max)</c> JSON array parameter the operations batches read with <c>OPENJSON … WITH</c>: many
/// rows in one statement without a table type in the schema (the M2 pattern, docs/data-model.md "Okuma yolları"). None
/// of these batches runs per message, so the per-message rule (no table variable, no temporary table) is not touched.
/// </summary>
internal static class OperationsJson
{
    /// <summary>The ISO form <c>OPENJSON</c> reads into <c>datetime2(3)</c>.</summary>
    public const string TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fff";

    /// <summary>Writes the rows of <paramref name="items"/> as one JSON array parameter named <paramref name="name"/>.</summary>
    public static void AddRows<T>(SqlCommand command, string name, IEnumerable<T> items, Action<Utf8JsonWriter, T> writeRow)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (T item in items)
            {
                writer.WriteStartObject();
                writeRow(writer, item);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        command.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>A UTC time as <see cref="TimestampFormat"/>.</summary>
    public static void WriteTime(Utf8JsonWriter writer, string property, DateTime value) =>
        writer.WriteString(property, DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString(TimestampFormat, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>A double, or null when it is absent or not finite (JSON has no NaN).</summary>
    public static void WriteNumber(Utf8JsonWriter writer, string property, double? value)
    {
        if (value is { } v && double.IsFinite(v))
        {
            writer.WriteNumber(property, v);
        }
        else
        {
            writer.WriteNull(property);
        }
    }

    /// <summary>A string, or null.</summary>
    public static void WriteStringOrNull(Utf8JsonWriter writer, string property, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(property);
        }
        else
        {
            writer.WriteString(property, value);
        }
    }
}
