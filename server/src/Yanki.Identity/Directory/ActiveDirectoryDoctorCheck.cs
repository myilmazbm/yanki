using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Diagnostics;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>
/// <c>yanki doctor</c> <c>ad</c>: for every enabled Active Directory source, binds with the sync
/// credential and runs one indexed search, and shows the latest sync report. Error when a source cannot
/// be bound or searched; Warning when the latest sync failed or reported per-user errors, and when the end dates of
/// accounts (accountExpires) are not seen: a global catalog does not hold them, a denied read hides them.
/// </summary>
internal sealed class ActiveDirectoryDoctorCheck(DirectoryStore store, DirectoryConnections connections, TimeProvider timeProvider) : IDoctorCheck
{
    public string Name => "ad";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check must report every failure instead of throwing.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DirectorySource> sources;
        try
        {
            sources = await store.ListActiveDirectorySourcesAsync(enabledOnly: true, cancellationToken);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return DoctorResult.Error($"Cannot read the identity sources: {ex.GetType().Name}.");
        }

        if (sources.Count == 0)
        {
            return DoctorResult.Ok("No Active Directory source is enabled.");
        }

        var probes = await Task.WhenAll(sources.Select(source => ProbeAsync(source, cancellationToken)));
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Probe probe in probes)
        {
            details[probe.Source.Name] = probe.Detail;
        }

        int failed = probes.Count(static p => p.Severity == DoctorSeverity.Error);
        int warned = probes.Count(static p => p.Severity == DoctorSeverity.Warning);
        int blind = probes.Count(static p => p.EndDatesUnseen);
        string unseen = blind > 0 ? string.Create(CultureInfo.InvariantCulture, $", {blind} without account end dates") : string.Empty;
        string summary = string.Create(CultureInfo.InvariantCulture, $"{sources.Count} source(s): {failed} unreachable, {warned} with sync problems{unseen}.");
        return failed > 0
            ? DoctorResult.Error(summary, details)
            : warned + blind > 0 ? DoctorResult.Warning(summary, details) : DoctorResult.Ok(summary, details);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check must report every failure instead of throwing.")]
    private async Task<Probe> ProbeAsync(DirectorySource source, CancellationToken cancellationToken)
    {
        long started = timeProvider.GetTimestamp();
        string bind;
        bool globalCatalog = false;
        DoctorSeverity severity = DoctorSeverity.Ok;
        try
        {
            ActiveDirectorySourceConfig config = ActiveDirectorySourceConfig.Parse(source.Config);
            globalCatalog = config.GlobalCatalog;
            await using ILdapConnection connection = await connections.ConnectForSyncAsync(config, cancellationToken);
            _ = await DirectoryAccountReader.FindUserAsync(connection, config, DirectoryAccountReader.ByObjectGuid(Guid.Empty), timeProvider, cancellationToken);
            bind = string.Create(CultureInfo.InvariantCulture, $"bind and search ok in {timeProvider.GetElapsedTime(started).TotalMilliseconds:0} ms");
        }
        catch (LdapOperationException ex)
        {
            bind = $"directory error: {ex.Failure} (LDAP result {ex.ResultCode})";
            severity = DoctorSeverity.Error;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            bind = "the stored configuration is invalid";
            severity = DoctorSeverity.Error;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException)
        {
            bind = "the bind account's password cannot be decrypted on this node";
            severity = DoctorSeverity.Error;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            bind = $"error: {ex.GetType().Name}";
            severity = DoctorSeverity.Error;
        }

        string last;
        long withoutExpiry = 0;
        try
        {
            last = await store.LatestReportAsync(source.Id, cancellationToken, probe: true) is { } report
                ? LastSync(report.At, report.Data, ref severity, out withoutExpiry)
                : "never synced";
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            last = "last sync unknown";
        }

        string? endDates = globalCatalog
            ? "end dates of accounts (accountExpires) are not seen through the global catalog, so an account whose date has passed stays active until it is disabled in the directory (docs/identity-directory.md, \"Global catalog\")"
            : withoutExpiry > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"the last sync read {withoutExpiry} account(s) without an end date attribute (accountExpires), so those stay active past their date until they are disabled in the directory: check that the sync account may read it")
                : null;
        return new Probe(source, bind + "; " + last + (endDates is null ? string.Empty : "; " + endDates), severity, endDates is not null);
    }

    private string LastSync(DateTime at, string? data, ref DoctorSeverity severity, out long withoutExpiry)
    {
        withoutExpiry = 0;
        string status = "unknown";
        long errors = 0;
        if (data is not null)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(data);
                if (document.RootElement.TryGetProperty("status", out JsonElement s) && s.ValueKind == JsonValueKind.String)
                {
                    status = s.GetString() ?? status;
                }

                if (document.RootElement.TryGetProperty("errorCount", out JsonElement e) && e.ValueKind == JsonValueKind.Number)
                {
                    errors = e.GetInt64();
                }

                // Absent in a report of a failed run and of an older build.
                if (document.RootElement.TryGetProperty(DirectorySyncReport.WithoutExpiry, out JsonElement w) && w.ValueKind == JsonValueKind.Number)
                {
                    withoutExpiry = w.GetInt64();
                }
            }
            catch (JsonException)
            {
            }
        }

        if (status != DirectorySyncReport.Succeeded && severity == DoctorSeverity.Ok)
        {
            severity = DoctorSeverity.Warning;
        }

        TimeSpan age = timeProvider.GetUtcNow().UtcDateTime - at;
        return string.Create(CultureInfo.InvariantCulture, $"last sync {status} ({errors} errors) {age.TotalMinutes:0} min ago");
    }

    /// <param name="Source">The probed source.</param>
    /// <param name="Detail">Its line in the report.</param>
    /// <param name="Severity">Of the bind, the search and the latest sync.</param>
    /// <param name="EndDatesUnseen">Accounts of the source come without accountExpires: a warning of its own, not a sync problem.</param>
    private sealed record Probe(DirectorySource Source, string Detail, DoctorSeverity Severity, bool EndDatesUnseen);
}
