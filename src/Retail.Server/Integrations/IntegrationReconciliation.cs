using Retail.Integrations.V1;

namespace Retail.Server.Integrations;

internal sealed partial class IntegrationStore
{
    public async Task<(byte[] Payload, string SecretReference)?> ReadForReconciliationAsync(Guid id, string adapter,
        string operation, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            SELECT e.request, r.secret_reference FROM integration_exchange e JOIN integration_rule r ON r.id = e.rule_id
            WHERE e.id = $1 AND e.adapter = $2 AND e.operation = $3 AND e.status = $4;
            """, id, adapter, operation, (int)ExchangeStatus.NeedsReview);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetFieldValue<byte[]>(0), row.GetString(1)) : null;
    }

    public async Task FinishReconciliationAsync(Guid id, Guid actor, string adapter, string operation, bool accepted, CancellationToken token)
    {
        var status = accepted ? ExchangeStatus.Succeeded : ExchangeStatus.Rejected;
        var code = accepted ? "gis-mt-accepted" : "gis-mt-rejected";
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var update = Command(connection, transaction, """
            UPDATE integration_exchange SET status = $5, code = $6, reconcile_required = false
            WHERE id = $1 AND adapter = $2 AND operation = $3 AND status = $4 RETURNING attempts;
            """, id, adapter, operation, (int)ExchangeStatus.NeedsReview, (int)status, code);
        if (await update.ExecuteScalarAsync(token) is int attempt)
        {
            await AppendHistoryAsync(connection, transaction, id, attempt, status, code, token);
            await audit.AppendAsync(transaction, actor, "marking.write_off_reconciled", id, token);
        }
        await transaction.CommitAsync(token);
    }
}
