using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.Handoff;

/// <summary>SQL implementation of <see cref="ISignInHandoffStore"/>: one insert, one atomic consume.</summary>
internal sealed class SqlSignInHandoffStore(SqlConnectionSource connections, TimeProvider timeProvider) : ISignInHandoffStore
{
    public async ValueTask<string> CreateAsync(
        Guid userId,
        SessionAuthMethod authMethod,
        string clientBinding,
        TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientBinding);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(clientBinding.Length, 128);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, ISignInHandoffStore.MaxLifetime);

        string code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        DateTime now = Now();

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO sign_in_handoffs (id, code_hash, user_id, auth_method, client_binding, created_at, expires_at)
            VALUES (@id, @hash, @user, @method, @binding, @now, @expires);
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = Yanki.Data.ValueGeneration.SequentialGuid.Next();
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 88).Value = Hash(code);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@method", SqlDbType.TinyInt).Value = (byte)authMethod;
        command.Parameters.Add("@binding", SqlDbType.NVarChar, 128).Value = clientBinding;
        AddTimestamp(command, "@now", now);
        AddTimestamp(command, "@expires", now + lifetime);
        await command.ExecuteNonQueryAsync(cancellationToken);

        return code;
    }

    public async ValueTask<SignInHandoffRedemption?> RedeemAsync(string code, string clientBinding, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(clientBinding))
        {
            return null;
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE sign_in_handoffs
            SET consumed_at = @now
            OUTPUT inserted.user_id, inserted.auth_method, inserted.client_binding
            WHERE code_hash = @hash AND consumed_at IS NULL AND expires_at > @now;
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 88).Value = Hash(code);
        AddTimestamp(command, "@now", Now());

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var redemption = new SignInHandoffRedemption(reader.GetGuid(0), (SessionAuthMethod)reader.GetByte(1));
        bool bound = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(reader.GetString(2)),
            Encoding.UTF8.GetBytes(clientBinding));
        return bound ? redemption : null;
    }

    public async ValueTask<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("DELETE FROM sign_in_handoffs WHERE expires_at <= @now;", connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        AddTimestamp(command, "@now", Now());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Hash(string code) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    private DateTime Now()
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private static void AddTimestamp(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
