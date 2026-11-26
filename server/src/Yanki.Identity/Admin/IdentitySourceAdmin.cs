using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Data;
using Yanki.Data.ValueGeneration;

namespace Yanki.Identity.Admin;

/// <summary>How an admin operation ended.</summary>
internal enum AdminOutcome
{
    Ok = 0,
    NotFound = 1,
    Invalid = 2,
    Conflict = 3,
}

/// <summary>Outcome of an admin operation with its value or its errors (keyed by request field).</summary>
internal sealed record AdminResult<T>(AdminOutcome Outcome, T? Value, IReadOnlyDictionary<string, string[]>? Errors = null, string? Detail = null)
{
    public static AdminResult<T> Success(T value) => new(AdminOutcome.Ok, value);

    public static AdminResult<T> NotFound() => new(AdminOutcome.NotFound, default);

    public static AdminResult<T> Conflict(string detail) => new(AdminOutcome.Conflict, default, Detail: detail);

    public static AdminResult<T> Invalid(string field, params string[] errors) =>
        new(AdminOutcome.Invalid, default, new Dictionary<string, string[]>(StringComparer.Ordinal) { [field] = errors });
}

/// <summary>
/// Identity source CRUD. The kind-specific <c>config</c> goes through the kind's
/// <see cref="IIdentitySourceConfigHandler"/> both ways: <c>PrepareAsync</c> on every write (secrets
/// protected, absent secrets carried over), <c>Redact</c> on every read. Each write and its audit row
/// share one SQL transaction.
/// </summary>
internal sealed partial class IdentitySourceAdmin
{
    public const int MaxNameLength = 128;
    public const int MaxHomeDomainLength = 255;

    private const string SelectColumns = "id, kind, name, home_domain, config, enabled, created_at, updated_at";

    private readonly SqlConnectionSource _connections;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<IdentitySourceAdmin> _logger;
    private readonly Dictionary<IdentitySourceKind, IIdentitySourceConfigHandler> _handlers = [];

    public IdentitySourceAdmin(
        SqlConnectionSource connections,
        TimeProvider timeProvider,
        IEnumerable<IIdentitySourceConfigHandler> handlers,
        ILogger<IdentitySourceAdmin> logger)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _connections = connections;
        _timeProvider = timeProvider;
        _logger = logger;

        // The last registration of a kind wins, as with any single service in the container.
        foreach (IIdentitySourceConfigHandler handler in handlers)
        {
            _handlers[handler.Kind] = handler;
        }
    }

    public async Task<IReadOnlyList<IdentitySourceResponse>> ListAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await _connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command($"SELECT {SelectColumns} FROM identity_sources ORDER BY name;", connection, null);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        var sources = new List<IdentitySourceResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            sources.Add(Read(reader));
        }

        return sources;
    }

    public async Task<IdentitySourceResponse?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await _connections.OpenAsync(cancellationToken);
        StoredSource? stored = await LoadAsync(connection, id, cancellationToken);
        return stored is null ? null : ToResponse(stored);
    }

    public async Task<AdminResult<IdentitySourceResponse>> CreateAsync(
        AdminActor actor,
        CreateIdentitySourceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ValidateName(request.Name) is { } nameError)
        {
            return AdminResult<IdentitySourceResponse>.Invalid("name", nameError);
        }

        if (string.IsNullOrWhiteSpace(request.HomeDomain) || request.HomeDomain.Length > MaxHomeDomainLength
            || request.HomeDomain.Trim().Length != request.HomeDomain.Length)
        {
            return AdminResult<IdentitySourceResponse>.Invalid(
                "homeDomain", $"Required, without surrounding white space, at most {MaxHomeDomainLength} characters.");
        }

        if (!_handlers.TryGetValue(request.Kind, out IIdentitySourceConfigHandler? handler))
        {
            return AdminResult<IdentitySourceResponse>.Invalid("kind", "No configuration handler is installed for this kind.");
        }

        if (request.Config.ValueKind != JsonValueKind.Object)
        {
            return AdminResult<IdentitySourceResponse>.Invalid("config", "Required, a JSON object.");
        }

        IdentitySourceConfigResult prepared = await handler.PrepareAsync(request.Config, existingConfig: null, cancellationToken);
        if (!prepared.IsValid)
        {
            return ConfigInvalid(prepared);
        }

        Guid id = SequentialGuid.Next();
        DateTime now = IdentitySql.Now(_timeProvider);

        await using SqlConnection connection = await _connections.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (SqlCommand insert = Command(
                """
                INSERT INTO identity_sources (id, kind, name, home_domain, config, enabled, created_at, updated_at)
                VALUES (@id, @kind, @name, @homeDomain, @config, @enabled, @now, @now);
                """,
                connection,
                transaction))
            {
                insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                insert.Parameters.Add("@kind", SqlDbType.TinyInt).Value = (byte)request.Kind;
                insert.Parameters.Add("@name", SqlDbType.NVarChar, MaxNameLength).Value = request.Name;
                insert.Parameters.Add("@homeDomain", SqlDbType.NVarChar, MaxHomeDomainLength).Value = request.HomeDomain;
                insert.Parameters.Add("@config", SqlDbType.NVarChar, -1).Value = prepared.Config;
                insert.Parameters.Add("@enabled", SqlDbType.Bit).Value = request.Enabled;
                IdentitySql.AddTimestamp(insert, "@now", now);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await AdminAudit.WriteAsync(
                connection,
                transaction,
                _connections.CommandTimeoutSeconds,
                now,
                actor,
                AdminAudit.IdentitySourceCreate,
                AdminAudit.TargetIdentitySource,
                id,
                actor.ViaCommandLine
                    ? (object)new { kind = request.Kind.ToString(), name = request.Name, homeDomain = request.HomeDomain, enabled = request.Enabled, via = "cli", operatorSid = actor.OperatorSid }
                    : new { kind = request.Kind.ToString(), name = request.Name, homeDomain = request.HomeDomain, enabled = request.Enabled },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException ex) when (AdminSql.IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return AdminResult<IdentitySourceResponse>.Conflict("An identity source with this name already exists.");
        }

        LogChanged(_logger, AdminAudit.IdentitySourceCreate, id, actor.UserId);
        return AdminResult<IdentitySourceResponse>.Success(ToResponse(new StoredSource(
            id, request.Kind, request.Name, request.HomeDomain, prepared.Config, request.Enabled, now, now)));
    }

    public async Task<AdminResult<IdentitySourceResponse>> UpdateAsync(
        AdminActor actor,
        Guid id,
        UpdateIdentitySourceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ValidateName(request.Name) is { } nameError)
        {
            return AdminResult<IdentitySourceResponse>.Invalid("name", nameError);
        }

        if (request.Config.ValueKind != JsonValueKind.Object)
        {
            return AdminResult<IdentitySourceResponse>.Invalid("config", "Required, a JSON object.");
        }

        StoredSource? stored;
        await using (SqlConnection reading = await _connections.OpenAsync(cancellationToken))
        {
            stored = await LoadAsync(reading, id, cancellationToken);
        }

        if (stored is null)
        {
            return AdminResult<IdentitySourceResponse>.NotFound();
        }

        if (!_handlers.TryGetValue(stored.Kind, out IIdentitySourceConfigHandler? handler))
        {
            return AdminResult<IdentitySourceResponse>.Invalid("kind", "No configuration handler is installed for this source's kind.");
        }

        // Outside the transaction: protecting a secret can reach a domain controller (DPAPI-NG).
        // The update below only applies if the row is still what was read, so a concurrent change
        // (which could carry a different secret over) is never silently overwritten.
        IdentitySourceConfigResult prepared = await handler.PrepareAsync(request.Config, stored.Config, cancellationToken);
        if (!prepared.IsValid)
        {
            return ConfigInvalid(prepared);
        }

        DateTime now = IdentitySql.Now(_timeProvider);
        await using SqlConnection connection = await _connections.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (SqlCommand update = Command(
                """
                UPDATE identity_sources
                SET name = @name, enabled = @enabled, config = @config, updated_at = @now
                WHERE id = @id
                  AND updated_at = @oldUpdatedAt
                  AND name = @oldName
                  AND enabled = @oldEnabled
                  AND ((config IS NULL AND @oldConfig IS NULL) OR config = @oldConfig);
                """,
                connection,
                transaction))
            {
                update.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                update.Parameters.Add("@name", SqlDbType.NVarChar, MaxNameLength).Value = request.Name;
                update.Parameters.Add("@enabled", SqlDbType.Bit).Value = request.Enabled;
                update.Parameters.Add("@config", SqlDbType.NVarChar, -1).Value = prepared.Config;
                IdentitySql.AddTimestamp(update, "@now", now);
                IdentitySql.AddTimestamp(update, "@oldUpdatedAt", stored.UpdatedAt);
                update.Parameters.Add("@oldName", SqlDbType.NVarChar, MaxNameLength).Value = stored.Name;
                update.Parameters.Add("@oldEnabled", SqlDbType.Bit).Value = stored.Enabled;
                update.Parameters.Add("@oldConfig", SqlDbType.NVarChar, -1).Value = (object?)stored.Config ?? DBNull.Value;

                if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return AdminResult<IdentitySourceResponse>.Conflict(
                        "The identity source was changed or deleted concurrently; read it again and retry.");
                }
            }

            await AdminAudit.WriteAsync(
                connection,
                transaction,
                _connections.CommandTimeoutSeconds,
                now,
                actor,
                AdminAudit.IdentitySourceUpdate,
                AdminAudit.TargetIdentitySource,
                id,
                new
                {
                    before = new { name = stored.Name, enabled = stored.Enabled },
                    after = new { name = request.Name, enabled = request.Enabled },
                    configChanged = !string.Equals(stored.Config, prepared.Config, StringComparison.Ordinal),
                },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException ex) when (AdminSql.IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return AdminResult<IdentitySourceResponse>.Conflict("An identity source with this name already exists.");
        }

        LogChanged(_logger, AdminAudit.IdentitySourceUpdate, id, actor.UserId);
        return AdminResult<IdentitySourceResponse>.Success(ToResponse(stored with
        {
            Name = request.Name,
            Enabled = request.Enabled,
            Config = prepared.Config,
            UpdatedAt = now,
        }));
    }

    public async Task<AdminResult<bool>> DeleteAsync(AdminActor actor, Guid id, CancellationToken cancellationToken)
    {
        DateTime now = IdentitySql.Now(_timeProvider);
        await using SqlConnection connection = await _connections.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            string? name = null;
            byte kind = 0;
            await using (SqlCommand delete = Command(
                "DELETE FROM identity_sources OUTPUT deleted.kind, deleted.name WHERE id = @id;",
                connection,
                transaction))
            {
                delete.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                await using SqlDataReader reader = await delete.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    kind = reader.GetByte(0);
                    name = reader.GetString(1);
                }
            }

            if (name is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return AdminResult<bool>.NotFound();
            }

            await AdminAudit.WriteAsync(
                connection,
                transaction,
                _connections.CommandTimeoutSeconds,
                now,
                actor,
                AdminAudit.IdentitySourceDelete,
                AdminAudit.TargetIdentitySource,
                id,
                new { kind = ((IdentitySourceKind)kind).ToString(), name },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException ex) when (AdminSql.IsReferenceViolation(ex))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return AdminResult<bool>.Conflict("The identity source still has users; disable it instead.");
        }

        LogChanged(_logger, AdminAudit.IdentitySourceDelete, id, actor.UserId);
        return AdminResult<bool>.Success(true);
    }

    private static string? ValidateName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.Trim().Length != name.Length
            ? $"Required, without surrounding white space, at most {MaxNameLength} characters."
            : null;

    private static AdminResult<IdentitySourceResponse> ConfigInvalid(IdentitySourceConfigResult prepared) =>
        AdminResult<IdentitySourceResponse>.Invalid(
            "config",
            prepared.Errors.Count > 0 ? [.. prepared.Errors] : ["The configuration was refused."]);

    private SqlCommand Command(string sql, SqlConnection connection, SqlTransaction? transaction) =>
        new(sql, connection, transaction) { CommandTimeout = _connections.CommandTimeoutSeconds };

    private async Task<StoredSource?> LoadAsync(SqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using SqlCommand command = Command($"SELECT {SelectColumns} FROM identity_sources WHERE id = @id;", connection, null);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadStored(reader) : null;
    }

    private IdentitySourceResponse Read(SqlDataReader reader) => ToResponse(ReadStored(reader));

    private static StoredSource ReadStored(SqlDataReader reader) => new(
        reader.GetGuid(0),
        (IdentitySourceKind)reader.GetByte(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetBoolean(5),
        reader.GetDateTime(6),
        reader.GetDateTime(7));

    private IdentitySourceResponse ToResponse(StoredSource source) => new(
        source.Id,
        source.Kind,
        source.Name,
        source.HomeDomain,
        source.Enabled,
        RedactedConfig(source),
        AdminSql.Utc(source.CreatedAt),
        AdminSql.Utc(source.UpdatedAt));

    /// <summary>
    /// The stored config is never returned as stored: without a handler for the kind nothing can
    /// tell which fields are secret, so nothing is returned at all.
    /// </summary>
    private JsonElement? RedactedConfig(StoredSource source)
    {
        if (source.Config is null || !_handlers.TryGetValue(source.Kind, out IIdentitySourceConfigHandler? handler))
        {
            return null;
        }

        using JsonDocument document = JsonDocument.Parse(handler.Redact(source.Config));
        return document.RootElement.Clone();
    }

    [LoggerMessage(EventId = 2501, Level = LogLevel.Information, Message = "Admin action {Action} on identity source {SourceId} by user {ActorId}.")]
    private static partial void LogChanged(ILogger logger, string action, Guid sourceId, Guid? actorId);

    private sealed record StoredSource(
        Guid Id,
        IdentitySourceKind Kind,
        string Name,
        string HomeDomain,
        string? Config,
        bool Enabled,
        DateTime CreatedAt,
        DateTime UpdatedAt);
}
