using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Retail.Access.V1;
using Retail.Audit;
using Retail.Inventory;

namespace Retail.Server.Access;

internal sealed partial class AccountStore(NpgsqlDataSource dataSource, IPasswordHasher<string> passwordHasher,
    PostgresAuditJournal audit) : IRegisterReceiptAuthority
{
    private const string LockRoleChanges = "SELECT pg_advisory_xact_lock(18750, 2);";
    private readonly string _dummyHash = passwordHasher.HashPassword("", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    public async Task InitializeAsync(IConfiguration configuration)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var gate = Command(connection, transaction, LockRoleChanges);
        await gate.ExecuteNonQueryAsync();
        await using var setup = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS access_user (
                id uuid PRIMARY KEY,
                login text NOT NULL UNIQUE,
                password_hash text NOT NULL
            );
            CREATE TABLE IF NOT EXISTS access_user_role (
                user_id uuid REFERENCES access_user(id) ON DELETE CASCADE,
                role text CHECK (role IN ('admin', 'cashier', 'stock_clerk', 'accountant')),
                PRIMARY KEY (user_id, role)
            );
            CREATE TABLE IF NOT EXISTS access_session (
                token_hash bytea PRIMARY KEY,
                user_id uuid NOT NULL REFERENCES access_user(id) ON DELETE CASCADE,
                expires_at timestamptz NOT NULL
            );
            CREATE INDEX IF NOT EXISTS access_session_expires ON access_session (expires_at);
            """);
        await setup.ExecuteNonQueryAsync();
        await InitializeSourceKeysAsync(connection, transaction);
        await InitializeManagerRoleAsync(connection, transaction);
        await InitializeRegisterOfflineAccessAsync(connection, transaction);
        await InitializeRegisterReceiptKeysAsync(connection, transaction);
        await InitializeRegisterPinAsync(connection, transaction, configuration);
        await InitializeRegisterSessionCertificateAsync(connection, transaction);

        await using var admin = Command(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM access_user_role WHERE role = 'admin');");
        if (await admin.ExecuteScalarAsync() is false)
        {
            var login = (configuration["RetailAdmin:Login"] ?? "").ToLowerInvariant();
            var password = configuration["RetailAdmin:Password"] ?? "";
            if (!AccountService.IsLogin(login) || !AccountService.IsNewPassword(password))
            {
                throw new InvalidOperationException("Set RetailAdmin__Login and RetailAdmin__Password (12–128 characters) for the initial administrator.");
            }

            var user = await InsertUserAsync(connection, transaction, login, password, ["admin"], null, CancellationToken.None);
            await audit.AppendAsync(transaction, null, "access.admin_bootstrapped", Guid.Parse(user.Id), CancellationToken.None);
        }

        await transaction.CommitAsync();
    }

    public async Task<User> CreateUserAsync(Guid actor, string login, string password, string[] roles,
        UserSource? source, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAccountAdministrationAsync(connection, transaction, actor, token);
        var user = await InsertUserAsync(connection, transaction, login, password, roles, source, token);
        await audit.AppendAsync(transaction, actor, "access.user_created", Guid.Parse(user.Id), token);
        await transaction.CommitAsync(token);
        return user;
    }

    public async Task<Session?> LoginAsync(string login, string password, Guid? register, byte[] receiptPublicKey, CancellationToken token,
        string? certificate = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            SELECT u.id, u.password_hash,
                ARRAY(SELECT role FROM access_user_role WHERE user_id = u.id ORDER BY role), u.source_system, u.source_id
            FROM access_user AS u WHERE u.login = $1;
            """, login);
        User? user = null;
        var hash = _dummyHash;
        await using (var row = await query.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token))
            {
                hash = row.GetString(1);
                user = CreateUser(row.GetGuid(0), login, row.GetFieldValue<string[]>(2),
                    new UserSource(row.GetString(3), row.GetString(4)));
            }
        }

        if (passwordHasher.VerifyHashedPassword(login, hash, password) == PasswordVerificationResult.Failed
            || user is null)
        {
            return null;
        }

        await using var transaction = await connection.BeginTransactionAsync(token);
        RegisterOfflineTicket? offline = null;
        if (register is { } registerId)
        {
            await using var gate = Command(connection, transaction, LockRoleChanges);
            await gate.ExecuteNonQueryAsync(token);
            offline = await IssueRegisterTicketAsync(connection, transaction, Guid.Parse(user.Id), registerId, token, certificate);
            if (offline is not null && receiptPublicKey.Length != 0)
            {
                offline.ReceiptKeyId = await AddRegisterReceiptKeyAsync(connection, transaction, Guid.Parse(user.Id),
                    registerId, receiptPublicKey, token);
            }
        }

        var session = await IssueSessionAsync(connection, transaction, user, "access.login", register, token, certificate: certificate);
        session.OfflineTicket = offline;
        await transaction.CommitAsync(token);
        return session;
    }

    public async Task<(User User, Guid? Register, bool IsPin, string? Certificate)?> FindSessionAsync(string bearer, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            SELECT u.id, COALESCE(p.display_name, u.login),
                ARRAY(SELECT role FROM access_user_role WHERE user_id = u.id
                    AND (s.pin_role IS NULL OR role = s.pin_role) ORDER BY role),
                u.source_system, u.source_id, s.register_id, s.pin_role IS NOT NULL, s.client_certificate_sha256
            FROM access_session AS s JOIN access_user AS u ON u.id = s.user_id
            LEFT JOIN access_register_pin AS p ON p.user_id = u.id AND s.pin_role IS NOT NULL
            WHERE s.token_hash = $1 AND s.expires_at > now()
                AND (s.pin_role IS NULL OR ($2 AND p.user_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM access_user_role WHERE user_id = u.id AND role = s.pin_role
                )));
            """, TokenHash(bearer), _registerPinPepper is not null);
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        var isPin = row.GetBoolean(6);
        var user = ReadUser(row);
        if (isPin) { user.SourceSystem = ""; user.SourceId = ""; }
        return (user, row.IsDBNull(5) ? null : row.GetGuid(5), isPin, row.IsDBNull(7) ? null : row.GetString(7));
    }

    public async Task<User?> FindBySourceAsync(UserSource source, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            SELECT u.id, u.login, ARRAY(SELECT role FROM access_user_role WHERE user_id = u.id ORDER BY role),
                u.source_system, u.source_id
            FROM access_user AS u WHERE u.source_system = $1 AND u.source_id = $2;
            """, source.System, source.Id);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadUser(row) : null;
    }

    public async Task<User?> FindByLoginAsync(string login, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            SELECT u.id, u.login, ARRAY(SELECT role FROM access_user_role WHERE user_id = u.id ORDER BY role),
                u.source_system, u.source_id
            FROM access_user AS u WHERE u.login = $1;
            """, login);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadUser(row) : null;
    }

    public async Task<User> SetRolesAsync(Guid actor, Guid id, string[] roles, string[] expected, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAccountAdministrationAsync(connection, transaction, actor, token);

        await using var lookup = Command(connection, transaction, """
            SELECT u.id, u.login, ARRAY(SELECT role FROM access_user_role WHERE user_id = u.id ORDER BY role),
                u.source_system, u.source_id
            FROM access_user AS u WHERE u.id = $1;
            """, id);
        User user;
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            user = await row.ReadAsync(token) ? ReadUser(row)
                : throw new RpcException(new Status(StatusCode.NotFound, "The user does not exist."));
        }

        if (!roles.ToHashSet(StringComparer.Ordinal).SetEquals(user.Roles))
        {
            if (!expected.ToHashSet(StringComparer.Ordinal).SetEquals(user.Roles))
            {
                throw new RpcException(new Status(StatusCode.Aborted, "The user's roles have changed. Reload the user."));
            }

            if (user.Roles.Contains("admin") && !roles.Contains("admin"))
            {
                await using var otherAdmin = Command(connection, transaction,
                    "SELECT EXISTS (SELECT 1 FROM access_user_role WHERE role = 'admin' AND user_id <> $1);", id);
                if (await otherAdmin.ExecuteScalarAsync(token) is false)
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "The last administrator must retain the role."));
                }
            }

            await using var change = Command(connection, transaction, """
                WITH removed AS (
                    DELETE FROM access_user_role WHERE user_id = $1 AND NOT (role = ANY($2))
                )
                INSERT INTO access_user_role(user_id, role) SELECT $1, unnest($2::text[]) ON CONFLICT DO NOTHING;
                """, id, roles);
            await change.ExecuteNonQueryAsync(token);
            if (!roles.Contains("admin") && !roles.Contains("cashier"))
            {
                await using var revoke = Command(connection, transaction, "DELETE FROM access_register_ticket WHERE user_id = $1;", id);
                await revoke.ExecuteNonQueryAsync(token);
            }

            if (!roles.Contains("cashier") && !roles.Contains("manager"))
            {
                await using var retirePin = Command(connection, transaction, "DELETE FROM access_register_pin WHERE user_id = $1;", id);
                await retirePin.ExecuteNonQueryAsync(token);
            }
            await using var revokePinSessions = Command(connection, transaction,
                "DELETE FROM access_session WHERE user_id = $1 AND pin_role IS NOT NULL;", id);
            await revokePinSessions.ExecuteNonQueryAsync(token);

            await audit.AppendAsync(transaction, actor, "access.user_roles_changed", id, token);
            user.Roles.Clear();
            user.Roles.AddRange(roles);
        }

        await transaction.CommitAsync(token);
        return user;
    }

    private static async Task LockAccountAdministrationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid actor, CancellationToken token)
    {
        await using var gate = Command(connection, transaction, LockRoleChanges);
        await gate.ExecuteNonQueryAsync(token);
        await using var access = Command(connection, transaction,
            "SELECT EXISTS (SELECT 1 FROM access_user_role WHERE user_id = $1 AND role = 'admin');", actor);
        if (await access.ExecuteScalarAsync(token) is false)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Administrator role is required."));
        }
    }

    public async Task LogoutAsync(string bearer, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var delete = Command(connection, transaction,
            "DELETE FROM access_session WHERE token_hash = $1 RETURNING user_id;",
            TokenHash(bearer));
        if (await delete.ExecuteScalarAsync(token) is Guid userId)
        {
            await audit.AppendAsync(transaction, userId, "access.logout", userId, token);
        }

        await transaction.CommitAsync(token);
    }

    private async Task<User> InsertUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string login,
        string password, string[] roles, UserSource? source, CancellationToken token)
    {
        var id = Guid.CreateVersion7();
        source ??= new UserSource("local", id.ToString());
        await using var insert = Command(connection, transaction, """
            INSERT INTO access_user(id, login, password_hash, source_system, source_id) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT DO NOTHING RETURNING id;
            """, id, login, passwordHasher.HashPassword(login, password), source.System, source.Id);
        if (await insert.ExecuteScalarAsync(token) is null)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "This login or source key is already registered."));
        }

        await using var assign = Command(connection, transaction, """
            INSERT INTO access_user_role(user_id, role) SELECT $1, unnest($2::text[]);
            """, id, roles);
        await assign.ExecuteNonQueryAsync(token);
        return CreateUser(id, login, roles, source);
    }

    private static async Task InitializeSourceKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS access_schema (version integer PRIMARY KEY);
            """);
        await schema.ExecuteNonQueryAsync();
        await using var check = Command(connection, transaction, "SELECT 1 FROM access_schema WHERE version = 1;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(connection, transaction, """
            ALTER TABLE access_user ADD COLUMN source_system text, ADD COLUMN source_id text;
            UPDATE access_user SET source_system = 'local', source_id = id::text;
            ALTER TABLE access_user
                ALTER COLUMN source_system SET NOT NULL,
                ALTER COLUMN source_id SET NOT NULL,
                ADD UNIQUE (source_system, source_id);
            INSERT INTO access_schema VALUES (1);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static async Task InitializeManagerRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var check = Command(connection, transaction, "SELECT 1 FROM access_schema WHERE version = 2;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(connection, transaction, """
            ALTER TABLE access_user_role
                DROP CONSTRAINT access_user_role_role_check,
                ADD CONSTRAINT access_user_role_role_check
                    CHECK (role IN ('admin', 'cashier', 'stock_clerk', 'accountant', 'manager'));
            INSERT INTO access_schema VALUES (2);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static User ReadUser(NpgsqlDataReader row) => CreateUser(row.GetGuid(0), row.GetString(1),
        row.GetFieldValue<string[]>(2), new UserSource(row.GetString(3), row.GetString(4)));

    private static User CreateUser(Guid id, string login, string[] roles, UserSource source)
    {
        var user = new User { Id = id.ToString(), Login = login, SourceSystem = source.System, SourceId = source.Id };
        user.Roles.AddRange(roles);
        return user;
    }

    private static byte[] TokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private async Task<Session> IssueSessionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, User user,
        string action, Guid? register, CancellationToken token, string? pinRole = null, string? certificate = null)
    {
        var bearer = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var userId = Guid.Parse(user.Id);
        await using var issue = Command(connection, transaction, """
            WITH expired AS (DELETE FROM access_session WHERE expires_at <= now())
            INSERT INTO access_session (token_hash, user_id, expires_at, register_id, pin_role, client_certificate_sha256)
            VALUES ($1, $2, clock_timestamp() + CASE WHEN $4 = 'manager' THEN interval '2 minutes' ELSE interval '8 hours' END,
                NULLIF($3, '')::uuid, NULLIF($4, ''), NULLIF($5, ''));
            """, TokenHash(bearer), userId, register?.ToString() ?? "", pinRole ?? "", certificate ?? "");
        await issue.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, userId, action, userId, token);
        return new Session { User = user, Token = bearer, SyncChecksumVersion = 1 };
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }
}

internal sealed record UserSource(string System, string Id);
