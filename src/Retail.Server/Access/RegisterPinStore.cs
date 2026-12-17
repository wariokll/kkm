using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Retail.Access.V1;

namespace Retail.Server.Access;

internal sealed partial class AccountStore
{
    private byte[]? _registerPinPepper;

    private async Task InitializeRegisterPinAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IConfiguration configuration)
    {
        if (configuration["RetailRegisterPin:Pepper"] is { Length: > 0 } pepper)
        {
            if (!AccountService.IsTerminalKey(pepper))
                throw new InvalidOperationException("Set RetailRegisterPin__Pepper to 32 random bytes encoded as 64 hex digits.");
            _registerPinPepper = Convert.FromHexString(pepper);
        }

        await using var check = Command(connection, transaction, "SELECT 1 FROM access_schema WHERE version = 5;");
        if (await check.ExecuteScalarAsync() is not null) return;
        await using var migration = Command(connection, transaction, """
            CREATE TABLE access_register_terminal (
                id uuid PRIMARY KEY,
                key_hash bytea NOT NULL,
                blocked_until timestamptz NOT NULL DEFAULT '-infinity',
                failed_attempts integer NOT NULL DEFAULT 0
            );
            CREATE TABLE access_register_pin (
                user_id uuid PRIMARY KEY REFERENCES access_user(id) ON DELETE CASCADE,
                display_name text NOT NULL,
                pin_hash text NOT NULL,
                blocked_until timestamptz NOT NULL DEFAULT '-infinity',
                failed_attempts integer NOT NULL DEFAULT 0
            );
            ALTER TABLE access_register_receipt_key ADD COLUMN from_pin boolean NOT NULL DEFAULT false;
            ALTER TABLE access_session ADD COLUMN pin_role text CHECK (pin_role IN ('cashier','manager'));
            CREATE INDEX access_session_pin_user ON access_session(user_id) WHERE pin_role IS NOT NULL;
            CREATE INDEX access_session_pin_terminal ON access_session(register_id) WHERE pin_role IS NOT NULL;
            INSERT INTO access_schema VALUES (5);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private byte[] RegisterPinPepper => _registerPinPepper ??
        throw new RpcException(new Status(StatusCode.FailedPrecondition, "Register PIN authentication is not configured."));

    private string PinSecret(Guid user, string pin) =>
        Convert.ToBase64String(HMACSHA256.HashData(RegisterPinPepper, Encoding.ASCII.GetBytes($"{user:D}:{pin}")));

    public async Task<RegisterPinListReply> RegisterPinListAsync(Guid register, string key, CancellationToken token)
    {
        _ = RegisterPinPepper;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        await CheckTerminalAsync(connection, tx, register, key, lockRow: false, token);
        await using var query = Command(connection, tx, """
            SELECT p.user_id,p.display_name, array_agg(r.role ORDER BY r.role)
            FROM access_register_pin p JOIN access_user_role r ON r.user_id=p.user_id AND r.role IN ('cashier','manager')
            GROUP BY p.user_id ORDER BY p.display_name,p.user_id;
            """);
        var reply = new RegisterPinListReply();
        await using (var rows = await query.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                var employee = new RegisterPinEmployee { Id = rows.GetGuid(0).ToString(), DisplayName = rows.GetString(1) };
                employee.Roles.AddRange(rows.GetFieldValue<string[]>(2));
                reply.Employees.Add(employee);
            }
        }
        await tx.CommitAsync(token);
        return reply;
    }

    public async Task<Session> RegisterPinLoginAsync(Guid register, string key, Guid id, string pin, bool manager,
        byte[] receiptPublicKey, CancellationToken token, string? certificate)
    {
        _ = RegisterPinPepper;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        var terminalAttempts = await CheckTerminalAsync(connection, tx, register, key, lockRow: true, token);
        if (terminalAttempts >= 20) throw PinLimit();
        await using var lookup = Command(connection, tx, """
            SELECT p.display_name,p.pin_hash,
              CASE WHEN p.blocked_until > clock_timestamp() THEN p.failed_attempts ELSE 0 END,
              EXISTS(SELECT 1 FROM access_user_role WHERE user_id = p.user_id AND role = $2)
            FROM access_register_pin p WHERE p.user_id = $1 FOR UPDATE OF p;
            """, id, manager ? "manager" : "cashier");
        string? hash = null;
        string? display = null;
        var attempts = 0;
        var validRole = false;
        await using (var rows = await lookup.ExecuteReaderAsync(token))
        {
            if (await rows.ReadAsync(token))
            {
                display = rows.GetString(0);
                hash = rows.GetString(1);
                attempts = rows.GetInt32(2);
                validRole = rows.GetBoolean(3);
            }
        }
        if (attempts >= 5) throw PinLimit();
        var verified = passwordHasher.VerifyHashedPassword("", hash ?? _dummyHash, PinSecret(id, pin));
        if (verified == PasswordVerificationResult.Failed || !validRole || hash is null)
        {
            await using var failed = Command(connection, tx, """
                UPDATE access_register_terminal SET blocked_until =
                    CASE WHEN blocked_until > clock_timestamp() THEN blocked_until ELSE clock_timestamp() + interval '5 minutes' END,
                    failed_attempts = CASE WHEN blocked_until > clock_timestamp() THEN failed_attempts + 1 ELSE 1 END
                WHERE id = $1;
                """, register);
            await failed.ExecuteNonQueryAsync(token);
            await using var failedEmployee = Command(connection, tx, """
                UPDATE access_register_pin SET blocked_until =
                    CASE WHEN blocked_until > clock_timestamp() THEN blocked_until ELSE clock_timestamp() + interval '5 minutes' END,
                    failed_attempts = CASE WHEN blocked_until > clock_timestamp() THEN failed_attempts + 1 ELSE 1 END
                WHERE user_id = $1;
                """, id);
            await failedEmployee.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid employee or PIN."));
        }

        if (verified == PasswordVerificationResult.SuccessRehashNeeded)
        {
            await using var update = Command(connection, tx, "UPDATE access_register_pin SET pin_hash=$2 WHERE user_id=$1;",
                id, passwordHasher.HashPassword("", PinSecret(id, pin)));
            await update.ExecuteNonQueryAsync(token);
        }

        var role = manager ? "manager" : "cashier";
        var user = new User { Id = id.ToString(), Login = display!, Roles = { role } };
        var session = await IssueSessionAsync(connection, tx, user, "access.register_pin_login", register, token, role, certificate);
        if (!manager && receiptPublicKey.Length != 0)
            session.RegisterReceiptKeyId = await AddRegisterReceiptKeyAsync(connection, tx, id, register, receiptPublicKey, token, pin: true);
        await tx.CommitAsync(token);
        return session;
    }

    private static async Task<int> CheckTerminalAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid register,
        string key, bool lockRow, CancellationToken token)
    {
        await using var command = Command(connection, tx, """
            SELECT key_hash, CASE WHEN blocked_until > clock_timestamp() THEN failed_attempts ELSE 0 END
            FROM access_register_terminal WHERE id = $1
            """ + (lockRow ? " FOR UPDATE" : ""), register);
        await using var rows = await command.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token) ||
            !CryptographicOperations.FixedTimeEquals(rows.GetFieldValue<byte[]>(0), TerminalHash(key)))
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid register terminal."));
        return rows.GetInt32(1);
    }

    public async Task ChangeRegisterPinAsync(Guid actor, Guid employee, string? pin, string display, CancellationToken token)
    {
        var hash = pin is null ? null : passwordHasher.HashPassword("", PinSecret(employee, pin));
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        await LockAccountAdministrationAsync(connection, tx, actor, token);
        if (hash is not null)
        {
            await using var write = Command(connection, tx, """
                INSERT INTO access_register_pin(user_id,display_name,pin_hash)
                SELECT $1,$2,$3 WHERE EXISTS(SELECT 1 FROM access_user_role WHERE user_id=$1 AND role IN ('cashier','manager'))
                ON CONFLICT(user_id) DO UPDATE SET display_name=EXCLUDED.display_name, pin_hash=EXCLUDED.pin_hash,
                    blocked_until='-infinity', failed_attempts=0;
                """, employee, display, hash);
            if (await write.ExecuteNonQueryAsync(token) == 0)
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The employee needs the cashier or manager role."));
        }
        else
        {
            await using var remove = Command(connection, tx, "DELETE FROM access_register_pin WHERE user_id=$1;", employee);
            if (await remove.ExecuteNonQueryAsync(token) == 0) return;
        }
        await using var revoke = Command(connection, tx,
            "DELETE FROM access_session WHERE user_id=$1 AND pin_role IS NOT NULL;", employee);
        await revoke.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(tx, actor, pin is null ? "access.register_pin_revoked" : "access.register_pin_set", employee, token);
        await tx.CommitAsync(token);
    }

    public async Task<string> ChangeRegisterTerminalAsync(Guid actor, Guid register, bool grant, CancellationToken token)
    {
        if (grant) _ = RegisterPinPepper;
        var key = grant ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) : "";
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        await LockAccountAdministrationAsync(connection, tx, actor, token);
        await using var command = grant
            ? Command(connection, tx, """
                INSERT INTO access_register_terminal(id,key_hash) VALUES($1,$2)
                ON CONFLICT(id) DO UPDATE SET key_hash=EXCLUDED.key_hash,
                    blocked_until='-infinity', failed_attempts=0;
                """, register, TerminalHash(key))
            : Command(connection, tx, "DELETE FROM access_register_terminal WHERE id=$1;", register);
        if (await command.ExecuteNonQueryAsync(token) == 0) return key;
        await using var revoke = Command(connection, tx,
            "DELETE FROM access_session WHERE register_id=$1 AND pin_role IS NOT NULL;", register);
        await revoke.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(tx, actor, grant ? "access.register_terminal_provisioned" : "access.register_terminal_revoked",
            register, token);
        await tx.CommitAsync(token);
        return key;
    }

    private static byte[] TerminalHash(string key) => SHA256.HashData(Convert.FromHexString(key));
    private static RpcException PinLimit() => new(new Status(StatusCode.ResourceExhausted, "Too many PIN attempts. Try again later."));
}
