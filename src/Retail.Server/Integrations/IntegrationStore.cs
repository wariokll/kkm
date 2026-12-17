using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Audit;
using Retail.Integrations.V1;

namespace Retail.Server.Integrations;

internal sealed partial class IntegrationStore(NpgsqlDataSource dataSource, PostgresAuditJournal audit)
{
    private const string OperationColumns = "id, rule_id, adapter, operation, business_date, requested_by, status, attempts, code, result";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var schema = Command(connection, transaction, """
            SELECT pg_advisory_xact_lock(18750, 5);
            CREATE TABLE IF NOT EXISTS integration_rule (
                id uuid PRIMARY KEY,
                adapter text NOT NULL,
                operation text NOT NULL,
                effective_from date NOT NULL,
                enabled boolean NOT NULL,
                configuration bytea NOT NULL,
                secret_reference text NOT NULL,
                UNIQUE(adapter, operation, effective_from)
            );
            CREATE TABLE IF NOT EXISTS integration_exchange (
                id uuid PRIMARY KEY,
                rule_id uuid NOT NULL REFERENCES integration_rule(id),
                adapter text NOT NULL,
                operation text NOT NULL,
                business_date date NOT NULL,
                requested_by uuid NOT NULL,
                request bytea NOT NULL,
                status integer NOT NULL CHECK (status BETWEEN 1 AND 5),
                attempts integer NOT NULL DEFAULT 0,
                code text NOT NULL DEFAULT '',
                result bytea NOT NULL DEFAULT '\x',
                available_at timestamptz NOT NULL DEFAULT now(),
                lease_id uuid,
                reconcile_required boolean NOT NULL DEFAULT false,
                CHECK ((status = 2) = (lease_id IS NOT NULL))
            );
            CREATE INDEX IF NOT EXISTS integration_exchange_ready
                ON integration_exchange(available_at, id) WHERE status IN (1, 2);
            CREATE TABLE IF NOT EXISTS integration_exchange_history (
                position bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                exchange_id uuid NOT NULL REFERENCES integration_exchange(id),
                attempt integer NOT NULL,
                status integer NOT NULL,
                code text NOT NULL,
                occurred_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS integration_exchange_history_order
                ON integration_exchange_history(exchange_id, position);
            CREATE INDEX IF NOT EXISTS integration_exchange_queue_order
                ON integration_exchange_history(position) WHERE attempt = 0 AND status = 1 AND code = 'queued';
            """);
        await schema.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<IntegrationRule> PublishAsync(Guid id, Guid actor, DateOnly start, IntegrationRule rule, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var insert = Command(connection, transaction, """
            INSERT INTO integration_rule(id, adapter, operation, effective_from, enabled, configuration, secret_reference)
            VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT DO NOTHING;
            """, id, rule.Adapter, rule.Operation, start, rule.Enabled, rule.Configuration.ToByteArray(), rule.SecretReference);
        if (await insert.ExecuteNonQueryAsync(token) == 1)
        {
            await audit.AppendAsync(transaction, actor, "integration.rule_published", id, token);
        }
        else
        {
            var stored = await ReadRuleAsync(connection, transaction, "WHERE id = $1", token, id);
            if (!rule.Equals(stored))
            {
                throw Failure(StatusCode.AlreadyExists, "A different rule already uses the ID or effective date.");
            }
        }

        await transaction.CommitAsync(token);
        return rule;
    }

    public async Task<IntegrationRule?> ResolveAsync(string adapter, string operation, DateOnly date, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await ResolveAsync(connection, null, adapter, operation, date, token);
    }

    private static Task<IntegrationRule?> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string adapter, string operation, DateOnly date, CancellationToken token) =>
        ReadRuleAsync(connection, transaction, """
            WHERE adapter = $1 AND operation = $2 AND effective_from <= $3 ORDER BY effective_from DESC LIMIT 1
            """, token, adapter, operation, date);

    public async Task<EnqueueIntegrationReply> EnqueueAsync(Guid id, Guid actor, DateOnly businessDate,
        EnqueueIntegrationRequest request, bool operationAvailable, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var reply = await EnqueueAsync(connection, transaction, id, actor, businessDate, request, operationAvailable, token);
        await transaction.CommitAsync(token);
        return reply;
    }

    internal async Task<EnqueueIntegrationReply> EnqueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        Guid actor, DateOnly businessDate, EnqueueIntegrationRequest request, bool operationAvailable, CancellationToken token)
    {
        var existing = await ReadOperationAsync(connection, transaction, id, token);
        if (existing is { } recorded)
        {
            return ExistingOperation(recorded, actor, request);
        }

        if (!operationAvailable)
        {
            throw Failure(StatusCode.FailedPrecondition, "The requested operation is unavailable on this server.");
        }

        var rule = await ResolveAsync(connection, transaction, request.Adapter, request.Operation, businessDate, token);
        if (rule is not { Enabled: true })
        {
            throw Failure(StatusCode.FailedPrecondition, "There is no enabled integration rule for the business date.");
        }

        var ruleId = Guid.Parse(rule.Id);
        var payload = request.Payload.ToByteArray();
        await using var insert = Command(connection, transaction, """
            INSERT INTO integration_exchange(id, rule_id, adapter, operation, business_date, requested_by, request, status)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8) ON CONFLICT DO NOTHING;
            """, id, ruleId, request.Adapter, request.Operation, businessDate, actor, payload, (int)ExchangeStatus.Queued);
        if (await insert.ExecuteNonQueryAsync(token) == 0)
        {
            recorded = (await ReadOperationAsync(connection, transaction, id, token))!.Value;
            return ExistingOperation(recorded, actor, request);
        }

        await AppendHistoryAsync(connection, transaction, id, 0, ExchangeStatus.Queued, "queued", token);
        await audit.AppendAsync(transaction, actor, "integration.operation_queued", id, token);
        return new EnqueueIntegrationReply
        {
            Operation = new IntegrationOperation
            {
                Id = id.ToString(), RuleId = rule.Id, Adapter = request.Adapter, Operation = request.Operation,
                BusinessDate = request.BusinessDate, RequestedBy = actor.ToString(), Status = ExchangeStatus.Queued
            }
        };
    }

    private static EnqueueIntegrationReply ExistingOperation((IntegrationOperation Operation, byte[] Payload) saved,
        Guid actor, EnqueueIntegrationRequest request)
    {
        var operation = saved.Operation;
        if (!string.Equals(operation.RequestedBy, actor.ToString(), StringComparison.Ordinal))
        {
            throw Failure(StatusCode.PermissionDenied, "The operation belongs to another employee.");
        }

        if (operation.Adapter != request.Adapter || operation.Operation != request.Operation || operation.BusinessDate != request.BusinessDate
            || !saved.Payload.AsSpan().SequenceEqual(request.Payload.Span))
        {
            throw Failure(StatusCode.AlreadyExists, "The operation ID has different parameters.");
        }

        return new EnqueueIntegrationReply { Operation = operation, Duplicate = true };
    }

    public async Task<IntegrationOperation?> GetOperationAsync(Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return (await ReadOperationAsync(connection, null, id, token))?.Operation;
    }

    public async Task<ListIntegrationHistoryReply> ListHistoryAsync(Guid id, long after, int take, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var lookup = Command(connection, null, """
            SELECT position, attempt, status, code, occurred_at
            FROM integration_exchange_history WHERE exchange_id = $1 AND position > $2 ORDER BY position LIMIT $3;
            """, id, after, take + 1);
        await using var row = await lookup.ExecuteReaderAsync(token);
        var reply = new ListIntegrationHistoryReply();
        while (await row.ReadAsync(token))
        {
            if (reply.Entries.Count == take)
            {
                reply.HasMore = true;
                break;
            }

            reply.Entries.Add(new IntegrationHistoryEntry
            {
                Position = row.GetInt64(0), Attempt = row.GetInt32(1), Status = (ExchangeStatus)row.GetInt32(2),
                Code = row.GetString(3), OccurredAtUtc = row.GetDateTime(4).ToString("O", CultureInfo.InvariantCulture)
            });
        }

        return reply;
    }

    private static async Task<IntegrationRule?> ReadRuleAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string predicate, CancellationToken token, params object[] parameters)
    {
        await using var lookup = Command(connection, transaction, $"""
            SELECT id, adapter, operation, effective_from, enabled, configuration, secret_reference
            FROM integration_rule {predicate};
            """, parameters);
        await using var row = await lookup.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new IntegrationRule
        {
            Id = row.GetGuid(0).ToString(), Adapter = row.GetString(1), Operation = row.GetString(2),
            EffectiveFrom = FormatDate(row.GetFieldValue<DateOnly>(3)), Enabled = row.GetBoolean(4),
            Configuration = ByteString.CopyFrom(row.GetFieldValue<byte[]>(5)), SecretReference = row.GetString(6)
        } : null;
    }

    private static async Task<(IntegrationOperation Operation, byte[] Payload)?> ReadOperationAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid id, CancellationToken token)
    {
        await using var lookup = Command(connection, transaction, $"""
            SELECT {OperationColumns}, request FROM integration_exchange WHERE id = $1;
            """, id);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }
        var operation = new IntegrationOperation
        {
            Id = row.GetGuid(0).ToString(), RuleId = row.GetGuid(1).ToString(), Adapter = row.GetString(2),
            Operation = row.GetString(3), BusinessDate = FormatDate(row.GetFieldValue<DateOnly>(4)),
            RequestedBy = row.GetGuid(5).ToString(), Status = (ExchangeStatus)row.GetInt32(6), Attempts = row.GetInt32(7),
            ResultCode = row.GetString(8), Result = ByteString.CopyFrom(row.GetFieldValue<byte[]>(9))
        };
        return (operation, row.GetFieldValue<byte[]>(10));
    }

    private static async Task AppendHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        int attempt, ExchangeStatus status, string code, CancellationToken token)
    {
        await using var append = Command(connection, transaction, """
            INSERT INTO integration_exchange_history(exchange_id, attempt, status, code) VALUES ($1, $2, $3, $4);
            """, id, attempt, (int)status, code);
        await append.ExecuteNonQueryAsync(token);
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        params object[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }

    internal static RpcException Failure(StatusCode status, string details) => new(new Status(status, details));
}
