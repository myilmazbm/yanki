using System.Text;
using System.Text.Json;

namespace Yanki.Identity.Directory;

/// <summary>
/// The sync report an administrator reads (<c>audit_logs</c>, action <see cref="DirectoryStore.SyncReportAction"/>,
/// target the identity source). Counts and ids only: no UPN, name or address, so the report is not a
/// second copy of the directory.
/// </summary>
internal static class DirectorySyncReport
{
    public const string Succeeded = "succeeded";

    /// <summary>Applied, with per-user errors to look at.</summary>
    public const string CompletedWithErrors = "completed_with_errors";

    public const string Failed = "failed";

    /// <summary>Property: accounts read without accountExpires (<c>yanki doctor</c> reads it).</summary>
    public const string WithoutExpiry = "withoutExpiry";

    /// <summary>JSON of a run that applied <paramref name="plan"/>.</summary>
    public static string ForPlan(SyncPlan plan, DateTime startedAt, TimeSpan duration, int adminMembers, int skippedEntries, int withoutExpiry, int errorLimit)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Write(writer =>
        {
            writer.WriteString("status", plan.Errors.Count == 0 ? Succeeded : CompletedWithErrors);
            writer.WriteString("startedAt", startedAt);
            writer.WriteNumber("durationMs", (long)duration.TotalMilliseconds);
            writer.WriteNumber("seen", plan.Seen);
            writer.WriteNumber("created", plan.Inserts.Count);
            writer.WriteNumber("updated", plan.Updates.Count);
            writer.WriteNumber("unchanged", plan.Unchanged);
            writer.WriteNumber("disabled", plan.Disabled);
            writer.WriteNumber("vanished", plan.Vanished);
            writer.WriteNumber("reenabled", plan.Reenabled);
            writer.WriteNumber("skippedDisabled", plan.SkippedDisabled);
            writer.WriteNumber("skippedEntries", skippedEntries);
            writer.WriteNumber(WithoutExpiry, withoutExpiry);
            writer.WriteNumber("adminMembers", adminMembers);
            writer.WriteNumber("errorCount", plan.Errors.Count);
            writer.WriteStartArray("errors");
            foreach (SyncError error in plan.Errors.Take(errorLimit))
            {
                writer.WriteStartObject();
                writer.WriteString("kind", KindName(error.Kind));
                if (error.ObjectGuid is { } objectGuid)
                {
                    writer.WriteString("objectGuid", DirectoryAccount.FormatExternalId(objectGuid));
                }

                if (error.ConflictingUserId is { } conflicting)
                {
                    writer.WriteString("conflictingUserId", conflicting);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteBoolean("errorsTruncated", plan.Errors.Count > errorLimit);
        });
    }

    /// <summary>JSON of a run that changed nothing because it failed.</summary>
    public static string ForFailure(DateTime startedAt, TimeSpan duration, string failure) =>
        Write(writer =>
        {
            writer.WriteString("status", Failed);
            writer.WriteString("startedAt", startedAt);
            writer.WriteNumber("durationMs", (long)duration.TotalMilliseconds);
            writer.WriteString("failure", failure);
        });

    /// <summary>Stable snake_case name of an error kind.</summary>
    public static string KindName(SyncErrorKind kind) => kind switch
    {
        SyncErrorKind.MissingUpn => "missing_upn",
        SyncErrorKind.UpnTooLong => "upn_too_long",
        SyncErrorKind.NameCollision => "name_collision",
        SyncErrorKind.SidCollision => "sid_collision",
        SyncErrorKind.VanishGuard => "vanish_guard",
        _ => "unknown",
    };

    private static string Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
