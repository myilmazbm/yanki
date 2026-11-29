using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>
/// Writes the run's ledger for <c>yanki-seed audit</c> (format <c>yanki-wsload-ledger/1</c>, docs/load-tools.md
/// "Kayıp denetimi"): every client with what it received per conversation, every message with its id and its first
/// arrivals per path. User ordinals and ids only; no token, name or address.
/// </summary>
internal static class LedgerFile
{
    public static void Write(RunMetrics metrics, IReadOnlyList<VirtualClient> clients, Stream destination)
    {
        using var json = new Utf8JsonWriter(destination);
        json.WriteStartObject();
        json.WriteString("format", "yanki-wsload-ledger/1");
        json.WriteString("runId", metrics.RunId);
        json.WriteString("trafficStartUtc", metrics.TrafficStartUtc);
        json.WriteString("endUtc", DateTime.UtcNow);

        json.WriteStartArray("clients");
        foreach (VirtualClient client in clients)
        {
            json.WriteStartObject();
            json.WriteNumber("ordinal", client.Ordinal);
            json.WriteString("userId", client.UserId);
            json.WriteBoolean("welcomed", client.EverWelcomed && client.Synced);
            json.WriteStartArray("conversations");
            foreach ((Guid conversation, long w0, long contig, long[] above) in client.Snapshot())
            {
                json.WriteStartObject();
                json.WriteString("id", conversation);
                json.WriteNumber("w0", w0);
                json.WriteNumber("contig", contig);
                if (above.Length > 0)
                {
                    json.WriteStartArray("above");
                    foreach (long seq in above)
                    {
                        json.WriteNumberValue(seq);
                    }

                    json.WriteEndArray();
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.Flush();
        }

        json.WriteEndArray();

        json.WriteStartArray("messages");
        foreach (((Guid conversation, long seq), MessageRecord record) in metrics.Registry)
        {
            json.WriteStartObject();
            json.WriteString("c", conversation);
            json.WriteNumber("s", seq);
            json.WriteString("id", record.Id);
            bool delivered = record.First != long.MaxValue;
            json.WriteString("firstUtc", delivered ? metrics.ToUtc(record.First) : DateTime.MinValue);
            json.WriteString("lastUtc", delivered ? metrics.ToUtc(record.Last) : DateTime.MinValue);
            if (record.Exempt > 0)
            {
                // Only when some first arrival was exempt from the 10 s rule (docs/load-tools.md "Kayıp denetimi").
                json.WriteString("lastScopedUtc", record.LastScoped != 0 ? metrics.ToUtc(record.LastScoped) : DateTime.MinValue);
                json.WriteString("lastExemptUtc", metrics.ToUtc(record.LastExempt));
                json.WriteNumber("exempt", record.Exempt);
            }

            json.WriteStartArray("paths");
            foreach (long count in record.Paths)
            {
                json.WriteNumberValue(count);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }
}
