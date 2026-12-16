using Npgsql;
using Retail.Audit;

namespace Retail.Inventory;

public sealed class PostgresEventStore(NpgsqlDataSource dataSource, PostgresAuditJournal audit)
{
    public const string RegisterSaleType = "register.sale.v1";
    public const string RegisterReturnType = "register.return.v1";

    public async Task InitializeAsync()
    {
        await using var command = dataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS prototype_events (
                sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                event_id uuid NOT NULL UNIQUE,
                event_type text NOT NULL,
                payload bytea NOT NULL,
                written_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );
            """);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<EventAppendResult?> AppendAsync(Guid actor, Guid id, string type, byte[] payload,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await ReserveAsync(transaction, id, type, payload, cancellationToken);
        if (result is { Duplicate: false })
        {
            await audit.AppendAsync(transaction, actor, "event.appended", id, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async Task<EventAppendResult?> ReserveAsync(NpgsqlTransaction transaction, Guid id, string type,
        byte[] payload, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO prototype_events(event_id, event_type, payload)
            VALUES ($1, $2, $3)
            ON CONFLICT (event_id) DO NOTHING
            RETURNING sequence;
            """, transaction.Connection, transaction);
        AddEventParameters(insert, id, type, payload);
        if (await insert.ExecuteScalarAsync(cancellationToken) is long sequence)
        {
            return new EventAppendResult(sequence, Duplicate: false);
        }

        // A separate statement can see the committed row after a concurrent insert wins the conflict.
        await using var select = new NpgsqlCommand("""
            SELECT sequence FROM prototype_events
            WHERE event_id = $1 AND event_type = $2 AND payload = $3;
            """, transaction.Connection, transaction);
        AddEventParameters(select, id, type, payload);
        if (await select.ExecuteScalarAsync(cancellationToken) is long existingSequence)
        {
            return new EventAppendResult(existingSequence, Duplicate: true);
        }

        return null;
    }

    private static void AddEventParameters(NpgsqlCommand command, Guid id, string type, byte[] payload)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = type });
        command.Parameters.Add(new NpgsqlParameter { Value = payload });
    }
}

public sealed record EventAppendResult(long Sequence, bool Duplicate);

