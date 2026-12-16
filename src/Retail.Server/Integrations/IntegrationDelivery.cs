using Npgsql;
using Retail.Integrations.V1;

namespace Retail.Server.Integrations;

internal sealed record IntegrationDelivery(Guid Id, Guid LeaseId, string Adapter, string Operation, DateOnly BusinessDate,
    int Attempt, bool Reconcile, byte[] Payload, byte[] Configuration, string SecretReference);

internal sealed partial class IntegrationStore
{
    private const int MaxAttempts = 5;

    public async Task<IntegrationDelivery?> ClaimAsync(string[] adapters, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var claim = Command(connection, transaction, """
            SELECT e.id, e.adapter, e.operation, e.business_date, e.attempts, e.status = 2,
                e.reconcile_required, e.request, r.configuration, r.secret_reference
            FROM integration_exchange e JOIN integration_rule r ON r.id = e.rule_id
            WHERE e.status IN (1, 2) AND e.available_at <= now() AND e.adapter = ANY($1)
            ORDER BY e.available_at, e.id LIMIT 1 FOR UPDATE OF e SKIP LOCKED;
            """, (object)adapters);
        Guid id;
        int attempts;
        IntegrationDelivery delivery;
        bool interrupted;
        using (var row = await claim.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return null;
            }

            id = row.GetGuid(0);
            attempts = row.GetInt32(4);
            interrupted = row.GetBoolean(5);
            delivery = new IntegrationDelivery(id, Guid.NewGuid(), row.GetString(1), row.GetString(2),
                row.GetFieldValue<DateOnly>(3), attempts + 1, interrupted || row.GetBoolean(6), row.GetFieldValue<byte[]>(7),
                row.GetFieldValue<byte[]>(8), row.GetString(9));
        }

        if (interrupted)
        {
            await AppendHistoryAsync(connection, transaction, id, attempts, ExchangeStatus.Running, "attempt-interrupted", token);
        }

        if (attempts >= MaxAttempts)
        {
            await using var exhausted = Command(connection, transaction, """
                UPDATE integration_exchange SET status = $2, lease_id = NULL, code = 'attempts-exhausted' WHERE id = $1;
                """, id, (int)ExchangeStatus.NeedsReview);
            await exhausted.ExecuteNonQueryAsync(token);
            await AppendHistoryAsync(connection, transaction, id, attempts, ExchangeStatus.NeedsReview, "attempts-exhausted", token);
            await transaction.CommitAsync(token);
            return null;
        }

        await using var assign = Command(connection, transaction, """
            UPDATE integration_exchange SET status = $2, attempts = $3, lease_id = $4,
                available_at = now() + interval '30 seconds', code = '' WHERE id = $1;
            """, id, (int)ExchangeStatus.Running, delivery.Attempt, delivery.LeaseId);
        await assign.ExecuteNonQueryAsync(token);
        await AppendHistoryAsync(connection, transaction, id, delivery.Attempt, ExchangeStatus.Running, "attempt-started", token);
        await transaction.CommitAsync(token);
        return delivery;
    }

    public async Task FinishAsync(IntegrationDelivery delivery, AdapterResult result, bool uncertain, CancellationToken token)
    {
        var status = result.Outcome switch
        {
            IntegrationOutcome.Succeeded => ExchangeStatus.Succeeded,
            IntegrationOutcome.Rejected => ExchangeStatus.Rejected,
            IntegrationOutcome.Retry when delivery.Attempt < MaxAttempts => ExchangeStatus.Queued,
            _ => ExchangeStatus.NeedsReview
        };
        var wait = TimeSpan.FromSeconds(1 << (delivery.Attempt - 1));
        var code = status == ExchangeStatus.NeedsReview && result.Outcome == IntegrationOutcome.Retry
            ? "attempts-exhausted" : result.Code;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var finish = Command(connection, transaction, """
            UPDATE integration_exchange SET status = $3, code = $4, result = $5, lease_id = NULL,
                available_at = now() + $6, reconcile_required = $7 WHERE id = $1 AND lease_id = $2;
            """, delivery.Id, delivery.LeaseId, (int)status, code, result.Payload.ToArray(), wait,
            status == ExchangeStatus.Queued && (uncertain || delivery.Reconcile));
        if (await finish.ExecuteNonQueryAsync(token) == 1)
        {
            await AppendHistoryAsync(connection, transaction, delivery.Id, delivery.Attempt, status, code, token);
        }
        await transaction.CommitAsync(token);
    }
}
