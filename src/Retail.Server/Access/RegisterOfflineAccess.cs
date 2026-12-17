using System.Security.Cryptography;
using Npgsql;
using Retail.Access.V1;

namespace Retail.Server.Access;

internal sealed partial class AccountStore
{
    private static async Task InitializeRegisterOfflineAccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var check = Command(connection, transaction, "SELECT 1 FROM access_schema WHERE version = 3;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(connection, transaction, """
            CREATE TABLE access_register_ticket (
                token_hash bytea PRIMARY KEY,
                user_id uuid NOT NULL REFERENCES access_user(id) ON DELETE CASCADE,
                register_id uuid NOT NULL,
                expires_at timestamptz NOT NULL
            );
            CREATE INDEX access_register_ticket_expiry ON access_register_ticket (expires_at);
            CREATE INDEX access_register_ticket_user ON access_register_ticket (user_id);
            INSERT INTO access_schema VALUES (3);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static async Task<RegisterOfflineTicket?> IssueRegisterTicketAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid user, Guid register, CancellationToken token, string? certificate)
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var issue = Command(connection, transaction, """
            WITH expired AS (DELETE FROM access_register_ticket WHERE expires_at <= now())
            INSERT INTO access_register_ticket (token_hash, user_id, register_id, expires_at, client_certificate_sha256)
            SELECT $1, $2, $3, now() + interval '8 hours', NULLIF($4, '')
            WHERE EXISTS (SELECT 1 FROM access_user_role WHERE user_id = $2 AND role IN ('cashier', 'admin'))
            RETURNING expires_at;
            """, TokenHash(secret), user, register, certificate ?? "");
        if (await issue.ExecuteScalarAsync(token) is not DateTime expiry)
        {
            return null;
        }

        var end = new DateTimeOffset(expiry, TimeSpan.Zero);
        return new RegisterOfflineTicket
        {
            Token = secret,
            IssuedAtUnixSeconds = end.AddHours(-8).ToUnixTimeSeconds(),
            ExpiresAtUnixSeconds = end.ToUnixTimeSeconds()
        };
    }

    public async Task<Session?> ResumeRegisterAsync(Guid register, string ticket, CancellationToken token, string? certificate)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var gate = Command(connection, transaction, LockRoleChanges);
        await gate.ExecuteNonQueryAsync(token);
        await using var lookup = Command(connection, transaction, """
            SELECT u.id, u.login, ARRAY(SELECT role FROM access_user_role WHERE user_id = u.id ORDER BY role),
                u.source_system, u.source_id
            FROM access_register_ticket t JOIN access_user u ON t.user_id = u.id
            WHERE t.token_hash = $1 AND t.register_id = $2 AND t.expires_at > now()
                AND t.client_certificate_sha256 IS NOT DISTINCT FROM NULLIF($3, '')
                AND EXISTS (SELECT 1 FROM access_user_role WHERE user_id = u.id AND role IN ('cashier', 'admin'));
            """, TokenHash(ticket), register, certificate ?? "");
        User user;
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return null;
            }

            user = ReadUser(row);
        }

        var session = await IssueSessionAsync(connection, transaction, user, "access.register_resumed", register, token, certificate: certificate);
        await transaction.CommitAsync(token);
        return session;
    }
}
