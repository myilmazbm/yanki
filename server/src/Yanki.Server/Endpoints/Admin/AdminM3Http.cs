using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.Core.Operations;
using Yanki.Core.Search;
using Yanki.Server.Endpoints.Chat;
using Yanki.Server.Endpoints.Teams;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>
/// Parsing, limits, cursors and mapping of the M3 admin endpoints (docs/admin-api.md "Admin paneli uçları (M3)").
/// Problems keep the admin API's body (RFC 9457, <c>TypedResults.Problem</c>); the texts are fixed English and never
/// carry an id, a name or anything read from the store.
/// </summary>
internal static class AdminM3Http
{
    /// <summary>Default and largest page of the client error, audit log and job lists.</summary>
    internal const int DefaultPage = 100;

    /// <summary>Largest page of the client error, audit log and job lists.</summary>
    internal const int MaxPage = 500;

    /// <summary>Default and largest page of the team and channel lists (the channel list's numbers are P5's).</summary>
    internal const int DefaultTeamPage = 100;

    /// <summary>Largest page of the team and channel lists.</summary>
    internal const int MaxTeamPage = 200;

    /// <summary>Default number of metric rows.</summary>
    internal const int DefaultMetricRows = 1_000;

    /// <summary>Largest number of metric rows in one answer.</summary>
    internal const int MaxMetricRows = 10_000;

    /// <summary>Most series names in one metrics request.</summary>
    internal const int MaxMetricNames = 20;

    /// <summary>A series name is at most this long (<c>metrics_1m.name nvarchar(64)</c>).</summary>
    internal const int MaxMetricNameLength = 64;

    /// <summary>The window when neither <c>from</c> nor <c>to</c> is given (and the span from a lone bound).</summary>
    internal static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);

    /// <summary>The widest window (metrics and client errors are kept 30 days by default, K11 c).</summary>
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

    /// <summary>A cursor is at most this many characters (as the search cursor, docs/protocol.md).</summary>
    internal const int MaxCursorLength = 1024;

    /// <summary>Longest <c>action</c> prefix (<c>audit_logs.action nvarchar(64)</c>).</summary>
    internal const int MaxActionLength = 64;

    /// <summary>Longest <c>targetType</c> and <c>targetId</c> filter.</summary>
    internal const int MaxTargetLength = 128;

    // Cursor kinds: a cursor of one list is refused by every other list (400).
    internal const char ClientErrorCursor = 'e';
    internal const char AuditCursor = 'a';
    internal const char JobCursor = 'j';
    internal const char TeamCursor = 't';
    internal const char ChannelCursor = 'c';
    internal const char LossAuditCursor = 'l';
    internal const char MemberCursor = 'm';

    /// <summary>The scope field of a team member list's cursor (a channel list carries the channel id instead).</summary>
    private const string TeamScope = "team";

    private const char Separator = '|';

    /// <summary><c>400</c> with a fixed text naming the parameter that is wrong.</summary>
    public static ProblemHttpResult BadRequest(string detail) =>
        TypedResults.Problem(detail: detail, statusCode: StatusCodes.Status400BadRequest);

    /// <summary><c>404</c>: no such target, a malformed path id or (where the store says so) an unknown user alike.</summary>
    public static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    /// <summary><c>403</c> of a moderation write the store refused (General, the last owner, a channel owner).</summary>
    public static ProblemHttpResult Refused() =>
        TypedResults.Problem(detail: "The operation is not allowed on this target.", statusCode: StatusCodes.Status403Forbidden);

    /// <summary><c>503</c>: a transient backend failure; the panel retries.</summary>
    public static ProblemHttpResult Unavailable() => TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary><c>501</c>: the implementation behind this route is not registered in this build.</summary>
    public static ProblemHttpResult NotImplemented() => ChatProblems.NotImplemented();

    /// <summary>A page limit (absent: <paramref name="defaultLimit"/>).</summary>
    public static bool TryParseLimit(string? text, int defaultLimit, int max, out int limit) =>
        ChatHttp.TryParseLimit(text, defaultLimit, max, out limit);

    /// <summary>
    /// A <c>[from, to)</c> window of RFC 3339 times with <c>Z</c> or an offset. Absent bounds: <c>to</c> = now, <c>from</c>
    /// = <c>to</c> − 24 h (or <c>to</c> = <c>from</c> + 24 h when only <c>from</c> is given, at most now). <c>from</c> must
    /// be before <c>to</c> and the window at most 31 days.
    /// </summary>
    public static bool TryParseWindow(string? from, string? to, DateTimeOffset now, out DateTime fromUtc, out DateTime toUtc)
    {
        fromUtc = toUtc = default;
        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        if (from is not null)
        {
            if (!ChatTimestampConverter.TryParse(from, out DateTimeOffset parsed))
            {
                return false;
            }

            start = parsed;
        }

        if (to is not null)
        {
            if (!ChatTimestampConverter.TryParse(to, out DateTimeOffset parsed))
            {
                return false;
            }

            end = parsed;
        }

        DateTimeOffset upper = end ?? (start is { } s ? Min(s + DefaultWindow, now) : now);
        DateTimeOffset lower = start ?? upper - DefaultWindow;
        if (lower >= upper || upper - lower > MaxWindow)
        {
            return false;
        }

        fromUtc = lower.UtcDateTime;
        toUtc = upper.UtcDateTime;
        return true;
    }

    /// <summary>An optional client error time bound (no default window: the list is paged).</summary>
    public static bool TryParseOptionalTime(string? text, out DateTime? value)
    {
        value = null;
        if (text is null)
        {
            return true;
        }

        if (!ChatTimestampConverter.TryParse(text, out DateTimeOffset parsed))
        {
            return false;
        }

        value = parsed.UtcDateTime;
        return true;
    }

    /// <summary>A UTC day as <c>YYYY-MM-DD</c>.</summary>
    public static bool TryParseDay(string text, out DateOnly day) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>A job state by its wire name (<c>pending</c>, <c>running</c>, <c>succeeded</c>, <c>dead</c>, <c>cancelled</c>).</summary>
    public static bool TryParseJobState(string text, out JobState state)
    {
        foreach (JobState candidate in Enum.GetValues<JobState>())
        {
            if (string.Equals(JobStateName(candidate), text, StringComparison.Ordinal))
            {
                state = candidate;
                return true;
            }
        }

        state = default;
        return false;
    }

    // ---- cursors: unpadded base64url of "<kind>|<field>|<field>...", opaque to the panel ----

    public static string EncodeClientError(ClientErrorPosition position) =>
        Encode(ClientErrorCursor, Ticks(position.ReceivedAt), Id(position.Id));

    public static bool TryDecodeClientError(string? text, out ClientErrorPosition? position)
    {
        position = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, ClientErrorCursor, 2, out string[] fields)
            || !TryTicks(fields[0], out DateTime at)
            || !TryId(fields[1], out Guid id))
        {
            return false;
        }

        position = new ClientErrorPosition(at, id);
        return true;
    }

    public static string EncodeAudit(AuditLogPosition position) => Encode(AuditCursor, Ticks(position.At), Id(position.Id));

    public static bool TryDecodeAudit(string? text, out AuditLogPosition? position)
    {
        position = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, AuditCursor, 2, out string[] fields) || !TryTicks(fields[0], out DateTime at) || !TryId(fields[1], out Guid id))
        {
            return false;
        }

        position = new AuditLogPosition(at, id);
        return true;
    }

    public static string EncodeJob(Guid beforeId) => Encode(JobCursor, Id(beforeId));

    public static bool TryDecodeJob(string? text, out Guid? beforeId)
    {
        beforeId = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, JobCursor, 1, out string[] fields) || !TryId(fields[0], out Guid id))
        {
            return false;
        }

        beforeId = id;
        return true;
    }

    // The folded name is the last field, so a separator inside it is kept (Split with a count).
    public static string EncodeTeam(AdminTeamCursor cursor) => Encode(TeamCursor, Id(cursor.Id), cursor.FoldedName);

    public static bool TryDecodeTeam(string? text, out AdminTeamCursor? cursor)
    {
        cursor = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, TeamCursor, 2, out string[] fields) || !TryId(fields[0], out Guid id))
        {
            return false;
        }

        cursor = new AdminTeamCursor(fields[1], id);
        return true;
    }

    public static string EncodeChannel(ChannelListCursor cursor) =>
        Encode(ChannelCursor, cursor.General ? "1" : "0", Id(cursor.Id), cursor.FoldedTitle);

    public static bool TryDecodeChannel(string? text, out ChannelListCursor? cursor)
    {
        cursor = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, ChannelCursor, 3, out string[] fields) || fields[0] is not ("0" or "1") || !TryId(fields[1], out Guid id))
        {
            return false;
        }

        cursor = new ChannelListCursor(fields[0] == "1", fields[2], id);
        return true;
    }

    // A loss audit cursor is bound to its day: a cursor of another day is a cursor of another list (400). When the request
    // names no day, the cursor's day is the request's (so a page read before UTC midnight still pages on after it).
    public static string EncodeLossAudit(DateOnly day, LossAuditPosition position) =>
        Encode(LossAuditCursor, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Id(position.SessionId));

    public static bool TryDecodeLossAudit(string? text, out DateOnly? day, out LossAuditPosition? position)
    {
        day = null;
        position = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, LossAuditCursor, 2, out string[] fields)
            || !TryParseDay(fields[0], out DateOnly cursorDay)
            || !TryId(fields[1], out Guid session))
        {
            return false;
        }

        day = cursorDay;
        position = new LossAuditPosition(session);
        return true;
    }

    // A member list's cursor is bound to its team and scope (the team, or one channel of it).
    public static string EncodeMembers(Guid teamId, Guid? channelId, Guid afterUserId) =>
        Encode(MemberCursor, Id(teamId), channelId is { } channel ? Id(channel) : TeamScope, Id(afterUserId));

    // Decoding is split from the binding check so the route keeps the documented order: a malformed cursor is 400 before
    // the path id is looked at (404); a well-formed cursor of another team or scope is 400 once the path id is parsed.
    public static bool TryDecodeMembers(string? text, out MembersCursor? position)
    {
        position = null;
        if (text is null)
        {
            return true;
        }

        if (!TryDecode(text, MemberCursor, 3, out string[] fields)
            || !TryId(fields[0], out Guid team)
            || !TryId(fields[2], out Guid user))
        {
            return false;
        }

        Guid? channel = null;
        if (!string.Equals(fields[1], TeamScope, StringComparison.Ordinal))
        {
            if (!TryId(fields[1], out Guid parsed))
            {
                return false;
            }

            channel = parsed;
        }

        position = new MembersCursor(team, channel, user);
        return true;
    }

    public static bool IsBoundTo(MembersCursor? position, Guid teamId, Guid? channelId) =>
        position is not { } p || (p.TeamId == teamId && p.ChannelId == channelId);

    // ---- mapping ----

    public static AdminNodeDto ToDto(ClusterNodeInfo node) => new(
        node.NodeId,
        node.HostName,
        node.Version,
        NodeRoles.Split(node.Roles),
        Utc(node.StartedAt),
        Utc(node.LastSeenAt));

    public static AdminSearchNodeDto ToDto(SearchNodeStatus status) => new(
        status.NodeId,
        status.Ready,
        status.DocumentCount,
        status.Position.ChangeId,
        Utc(status.UpdatedAt),
        status.Position.MessageId,
        status.FeedLagMs,
        status.IndexBytes,
        status.RebuildStartedAt is { } started ? Utc(started) : null,
        status.RebuildCompletedAt is { } completed ? Utc(completed) : null,
        status.RebuildDocumentCount);

    public static AdminMetricRowDto ToDto(MetricRow row) =>
        new(Utc(row.Bucket), row.NodeId, row.Name, row.Count, row.Sum, row.Min, row.Max, row.P50, row.P95, row.P99);

    public static AdminClientErrorDto ToDto(ClientErrorRecord error) => new(
        error.Id,
        Utc(error.OccurredAt),
        Utc(error.ReceivedAt),
        error.Platform,
        error.Kind,
        error.Message,
        error.UserId,
        error.AppVersion,
        error.Stack,
        error.Context);

    public static AdminLossAuditRowDto ToDto(LossAuditDayRow row) => new(
        row.SessionId,
        row.UserId,
        row.Platform,
        Utc(row.FirstSeenAt),
        Utc(row.LastSeenAtLeast),
        row.Requests,
        row.AuditsCompleted,
        row.ConversationsChecked,
        row.Mismatches,
        row.FailedOperations,
        row.Complete,
        row.AppVersion,
        row.LastCompletedAt is { } completed ? Utc(completed) : null);

    public static AdminAuditLogDto ToDto(AuditLogRecord row) =>
        new(row.Id, Utc(row.At), row.Action, row.ActorId, row.ActorName, row.TargetType, row.TargetId, row.Data);

    public static AdminJobDto ToDto(JobRecord job) => new(
        job.Id,
        job.Type,
        job.State,
        job.Attempts,
        job.MaxAttempts,
        Utc(job.RunAt),
        Utc(job.CreatedAt),
        job.CompletedAt is { } completed ? Utc(completed) : null,
        job.LastError);

    /// <summary>A team's member with its team role, or a channel's with its stored channel role (the same names on the wire).</summary>
    public static AdminMemberDto ToDto(AdminMemberRecord member) => new(
        member.UserId,
        member.ChannelRole ?? (member.TeamRole == TeamMemberRole.Owner ? ConversationRole.Owner : ConversationRole.Member));

    public static AdminTeamDto ToDto(AdminTeamRecord team) =>
        new(team.Id, team.Name, team.OwnerCount, team.MemberCount, team.GeneralChannelId);

    /// <summary>
    /// A channel as the admin panel sees it (K11 a): name, owner, member count, visibility, archive state. A private
    /// channel's topic is never shown to the administrator (P20 e: K11 (a) read literally; P4 still shows it to a non-member
    /// team owner); <c>isMember</c> is always false (the listing is not the admin's membership).
    /// </summary>
    public static ChannelDto ToAdminDto(ChannelRecord channel) => new(
        channel.Id,
        channel.TeamId,
        channel.Visibility,
        channel.MemberCount,
        IsMember: false,
        Title: channel.General ? null : channel.Title,
        Topic: channel.Visibility == ChannelVisibility.Public ? channel.Topic : null,
        General: channel.General,
        Archived: channel.Archived,
        OwnerId: channel.OwnerId);

    private static string JobStateName(JobState state) => state switch
    {
        JobState.Pending => "pending",
        JobState.Running => "running",
        JobState.Succeeded => "succeeded",
        JobState.Dead => "dead",
        JobState.Cancelled => "cancelled",
        _ => string.Empty,
    };

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static string Ticks(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).Ticks.ToString(CultureInfo.InvariantCulture);

    private static bool TryTicks(string text, out DateTime value)
    {
        value = default;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
            || ticks < DateTime.MinValue.Ticks
            || ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        value = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    private static string Id(Guid id) => id.ToString("D");

    private static bool TryId(string text, out Guid id) => ChatHttp.TryParseId(text, out id);

    private static string Encode(char kind, params string[] fields)
    {
        string text = kind + Separator.ToString() + string.Join(Separator, fields);
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
    }

    private static bool TryDecode(string text, char kind, int fieldCount, out string[] fields)
    {
        fields = [];
        if (text.Length == 0 || text.Length > MaxCursorLength || !Base64Url.IsValid(text))
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(Base64Url.DecodeFromChars(text));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (decoded.Length < 2 || decoded[0] != kind || decoded[1] != Separator)
        {
            return false;
        }

        fields = decoded[2..].Split(Separator, fieldCount);
        return fields.Length == fieldCount;
    }
}

/// <summary>A decoded admin member list cursor: the team and scope it was issued for (no channel: the team's list) and the
/// last user id of the page it ended.</summary>
internal sealed record MembersCursor(Guid TeamId, Guid? ChannelId, Guid AfterUserId);
