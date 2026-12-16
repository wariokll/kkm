using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Retail.Audit;

public sealed class PostgresAuditJournal(NpgsqlDataSource dataSource)
{
    private static readonly byte[] GenesisHash = new byte[32];
    private const string EntryColumns = "position, occurred_at, actor_id, action, subject_id, previous_hash, hash";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = Command(transaction, """
            SELECT pg_advisory_xact_lock(18750, 3);
            CREATE TABLE IF NOT EXISTS audit_head (
                singleton boolean PRIMARY KEY CHECK (singleton),
                position bigint NOT NULL CHECK (position >= 0),
                hash bytea NOT NULL CHECK (octet_length(hash) = 32)
            );
            INSERT INTO audit_head VALUES (true, 0, decode(repeat('00', 32), 'hex')) ON CONFLICT DO NOTHING;

            CREATE TABLE IF NOT EXISTS audit_entry (
                position bigint PRIMARY KEY CHECK (position > 0),
                occurred_at timestamptz NOT NULL,
                actor_id uuid,
                action text NOT NULL CHECK (action ~ '^[a-z][a-z._]+$'),
                subject_id uuid NOT NULL,
                previous_hash bytea NOT NULL CHECK (octet_length(previous_hash) = 32),
                hash bytea NOT NULL CHECK (octet_length(hash) = 32)
            );
            """);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task AppendAsync(NpgsqlTransaction transaction, Guid? actor, string action, Guid subject,
        CancellationToken token)
    {
        await using var head = Command(transaction, "SELECT position, hash FROM audit_head FOR UPDATE;");
        long position;
        byte[] previousHash;
        await using (var row = await head.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw new InvalidOperationException("The audit head is missing.");
            }

            position = checked(row.GetInt64(0) + 1);
            previousHash = row.GetFieldValue<byte[]>(1);
        }

        var now = DateTime.UtcNow;
        var occurredAt = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        var hash = CalculateHash(position, occurredAt, actor, action, subject, previousHash);
        await using var insert = Command(transaction, """
            INSERT INTO audit_entry (position, occurred_at, actor_id, action, subject_id, previous_hash, hash)
            VALUES ($1, $2, NULLIF($3, '')::uuid, $4, $5, $6, $7);
            """, position, occurredAt, actor?.ToString() ?? "", action, subject, previousHash, hash);
        await insert.ExecuteNonQueryAsync(token);
        await using var update = Command(transaction, "UPDATE audit_head SET position = $1, hash = $2;", position, hash);
        await update.ExecuteNonQueryAsync(token);
    }

    public async Task<IReadOnlyList<AuditRecord>> ListAsync(long after, int limit, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT {EntryColumns} FROM audit_entry WHERE position > $1 ORDER BY position LIMIT $2;
            """);
        AddParameters(command, after, limit);
        await using var rows = await command.ExecuteReaderAsync(token);
        var entries = new List<AuditRecord>();
        while (await rows.ReadAsync(token))
        {
            entries.Add(ReadEntry(rows));
        }

        return entries;
    }

    public async Task<AuditVerification> VerifyAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        await using var head = Command(transaction, "SELECT position, hash FROM audit_head;");
        long headPosition;
        byte[] headHash;
        await using (var row = await head.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return new AuditVerification(false, 0, 1);
            }

            headPosition = row.GetInt64(0);
            headHash = row.GetFieldValue<byte[]>(1);
        }

        long checkedEntries = 0;
        var previousHash = GenesisHash;
        await using var command = Command(transaction, $"SELECT {EntryColumns} FROM audit_entry ORDER BY position;");
        await using var entries = await command.ExecuteReaderAsync(token);
        while (await entries.ReadAsync(token))
        {
            var entry = ReadEntry(entries);
            var expectedPosition = checkedEntries + 1;
            if (entry.Position != expectedPosition || expectedPosition > headPosition
                || !entry.PreviousHash.AsSpan().SequenceEqual(previousHash)
                || !CalculateHash(entry.Position, entry.OccurredAt, entry.ActorId, entry.Action,
                    entry.SubjectId, previousHash).AsSpan().SequenceEqual(entry.Hash))
            {
                return new AuditVerification(false, checkedEntries, expectedPosition);
            }

            previousHash = entry.Hash;
            checkedEntries++;
        }

        if (checkedEntries != headPosition)
        {
            return new AuditVerification(false, checkedEntries, checkedEntries + 1);
        }

        return previousHash.AsSpan().SequenceEqual(headHash)
            ? new AuditVerification(true, checkedEntries, 0)
            : new AuditVerification(false, checkedEntries, headPosition);
    }

    private static AuditRecord ReadEntry(NpgsqlDataReader row) => new(row.GetInt64(0), row.GetDateTime(1),
        row.IsDBNull(2) ? null : row.GetGuid(2), row.GetString(3), row.GetGuid(4),
        row.GetFieldValue<byte[]>(5), row.GetFieldValue<byte[]>(6));

    private static byte[] CalculateHash(long position, DateTime occurredAt, Guid? actor, string action, Guid subject,
        byte[] previousHash)
    {
        var message = FormattableString.Invariant(
            $"retail-audit-v1\n{position}\n{occurredAt.Ticks}\n{actor:D}\n{action}\n{subject:D}\n{Convert.ToHexString(previousHash)}");
        return SHA256.HashData(Encoding.UTF8.GetBytes(message));
    }

    private static NpgsqlCommand Command(NpgsqlTransaction transaction, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        AddParameters(command, values);
        return command;
    }

    private static void AddParameters(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
    }
}

public sealed record AuditRecord(long Position, DateTime OccurredAt, Guid? ActorId, string Action,
    Guid SubjectId, byte[] PreviousHash, byte[] Hash);

public sealed record AuditVerification(bool Valid, long CheckedEntries, long FirstInvalidPosition);
