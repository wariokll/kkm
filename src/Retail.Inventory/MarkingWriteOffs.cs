using Grpc.Core;
using Npgsql;
using Retail.Marking;

namespace Retail.Inventory;

public sealed record MarkingWriteOffSelection(long LotId, string Identity, string ProductionBatch);
public sealed record MarkingWriteOffDispatch(bool Started, Guid? ExternalId, bool? Accepted);

public interface IInventoryMarkingWriteOffs
{
    Task<IReadOnlyDictionary<long, string>> ReadProductionBatchesAsync(Guid warehouse, long[] lotIds, CancellationToken token);
    Task ReserveAsync(NpgsqlTransaction transaction, Guid id, Guid actor, Guid warehouse, int productGroup,
        IReadOnlyList<MarkingWriteOffSelection> packages, byte[] request, CancellationToken token);
    Task<MarkingWriteOffDispatch> ReadDispatchAsync(Guid id, CancellationToken token);
    Task<bool> BeginDispatchAsync(Guid id, CancellationToken token);
    Task BindDocumentAsync(Guid id, Guid externalId, CancellationToken token);
    Task FinishAsync(Guid id, bool accepted, CancellationToken token);
}

internal sealed partial class PostgresInventory : IInventoryMarkingWriteOffs
{
    private static async Task InitializeMarkingWriteOffsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 33;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            CREATE TABLE inventory_marking_write_off (
                id uuid PRIMARY KEY,
                actor uuid NOT NULL REFERENCES access_user(id),
                request bytea NOT NULL,
                started boolean NOT NULL DEFAULT false,
                external_id uuid UNIQUE,
                accepted boolean,
                CHECK (external_id IS NULL OR started),
                CHECK (accepted IS DISTINCT FROM true OR external_id IS NOT NULL)
            );
            CREATE TABLE inventory_marking_write_off_lot (
                write_off_id uuid NOT NULL REFERENCES inventory_marking_write_off(id),
                lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                quantity_milli bigint NOT NULL CHECK (quantity_milli > 0),
                PRIMARY KEY (write_off_id, lot_id)
            );
            CREATE INDEX inventory_marking_write_off_lot_claim ON inventory_marking_write_off_lot(lot_id);
            CREATE TABLE inventory_marking_write_off_code (
                identity text PRIMARY KEY,
                write_off_id uuid NOT NULL REFERENCES inventory_marking_write_off(id)
            );
            CREATE INDEX inventory_marking_write_off_codes_by_document ON inventory_marking_write_off_code(write_off_id);
            INSERT INTO inventory_schema VALUES (33);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    async Task<IReadOnlyDictionary<long, string>> IInventoryMarkingWriteOffs.ReadProductionBatchesAsync(Guid warehouse, long[] lotIds,
        CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT lot.id, receipt.production_batch_number
            FROM inventory_lot lot JOIN inventory_marking_receipt_lot receipt ON receipt.lot_id = lot.id
            WHERE lot.warehouse_id = $1 AND lot.id = ANY($2) AND receipt.production_batch_number <> '';
            """, connection);
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = warehouse });
        query.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = lotIds });
        var batches = new Dictionary<long, string>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            batches.Add(rows.GetInt64(0), rows.GetString(1));
        }
        return batches;
    }

    async Task IInventoryMarkingWriteOffs.ReserveAsync(NpgsqlTransaction transaction, Guid id, Guid actor,
        Guid warehouse, int productGroup, IReadOnlyList<MarkingWriteOffSelection> packages, byte[] request, CancellationToken token)
    {
        await using var gate = Command(transaction, LockWrites);
        await gate.ExecuteNonQueryAsync(token);
        await using var occupied = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1
                UNION ALL SELECT 1 FROM inventory_egais_write_off_claim WHERE document_id = $1
                UNION ALL SELECT 1 FROM inventory_marked_sale WHERE receipt_id = $1
                UNION ALL SELECT 1 FROM inventory_marked_return WHERE receipt_id = $1
                UNION ALL SELECT 1 FROM inventory_marked_sale_cancellation WHERE receipt_id = $1);
            """, id);
        if (await occupied.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.AlreadyExists, "The write-off identifier belongs to another operation.");
        }
        var selected = packages.ToLookup(package => package.LotId);
        await using var query = Command(transaction, """
            SELECT lot.id, p.id, ARRAY(SELECT barcode FROM inventory_product_barcode WHERE product_id = p.id),
                coalesce(receipt.production_batch_number, '')
            FROM inventory_lot lot JOIN inventory_product p ON p.id = lot.product_id
            LEFT JOIN inventory_marking_receipt_lot receipt ON receipt.lot_id = lot.id
            WHERE lot.id = ANY($1) AND lot.warehouse_id = $2 AND p.marking_group_id = $3
                AND p.quantity_kind = 1 AND lot.egais_registration_id IS NULL;
            """, selected.Select(line => line.Key).ToArray(), warehouse, productGroup);
        var lines = new List<MovementLine>();
        await using (var rows = await query.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                var lot = rows.GetInt64(0);
                var barcodes = rows.GetFieldValue<string[]>(2);
                var batch = rows.GetString(3);
                var scans = selected[lot];
                if (scans.Any(scan => scan.ProductionBatch != batch))
                {
                    throw Failure(StatusCode.FailedPrecondition, "The selected production batch has changed. Prepare the write-off again.");
                }
                if (scans.Any(scan => !barcodes.Any(barcode => MarkingDataMatrix.MatchesGtin(barcode, scan.Identity.Substring(2, 14)))))
                {
                    throw Failure(StatusCode.InvalidArgument, "Each code must match the GTIN of its selected lot.");
                }
                lines.Add(new MovementLine(new SaleLineData(rows.GetGuid(1), scans.Count() * 1000L), lot));
            }
        }
        if (lines.Count != selected.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "Choose whole-package lots of one marking group from the specified warehouse.");
        }
        var identities = packages.Select(package => package.Identity).ToArray();
        await using var blocked = Command(transaction, """
            SELECT 1 FROM inventory_marked_sale_code WHERE identity = ANY($1)
            UNION ALL SELECT 1 FROM inventory_marking_write_off_code WHERE identity = ANY($1) LIMIT 1;
            """, (object)identities);
        if (await blocked.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "A code has already been sold, written off or reserved.");
        }
        var known = await ReadReceivedCodesAsync(transaction, identities, token);
        if (packages.Any(package => known.TryGetValue(package.Identity, out var code) && code.Lot != package.LotId))
        {
            throw Failure(StatusCode.FailedPrecondition, "A marking code belongs to a different received lot.");
        }
        var tracedLots = known.Values.Select(code => code.Lot).ToHashSet();
        if (packages.Any(package => tracedLots.Contains(package.LotId) && !known.ContainsKey(package.Identity)))
        {
            throw Failure(StatusCode.FailedPrecondition, "Every package in a tracked lot must match its incoming codes.");
        }
        var allocations = await AllocateStockAsync(transaction, warehouse, lines.Where(line => !tracedLots.Contains(line.LotId)).ToArray(), token);
        if (tracedLots.Count != 0)
        {
            allocations.AddRange(await AllocateStockAsync(transaction, warehouse, lines.Where(line => tracedLots.Contains(line.LotId)).ToArray(),
                token, trackedMarkingLots: true));
        }
        await using var save = Command(transaction, """
            WITH saved AS (
                INSERT INTO inventory_marking_write_off(id, actor, request) VALUES ($1, $2, $3) RETURNING id
            ), lots AS (
                INSERT INTO inventory_marking_write_off_lot(write_off_id, lot_id, quantity_milli)
                SELECT saved.id, lot.id, lot.quantity
                FROM saved CROSS JOIN unnest($4::bigint[], $5::bigint[]) AS lot(id, quantity)
            )
            INSERT INTO inventory_marking_write_off_code(write_off_id, identity) SELECT saved.id, unnest($6::text[]) FROM saved;
            """, id, actor, request, allocations.Select(line => line.Lot).ToArray(),
            allocations.Select(line => line.Quantity).ToArray(), identities);
        await save.ExecuteNonQueryAsync(token);
    }

    async Task<MarkingWriteOffDispatch> IInventoryMarkingWriteOffs.ReadDispatchAsync(Guid id, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT started, external_id, accepted FROM inventory_marking_write_off WHERE id = $1;
            """, connection);
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The marking write-off does not exist.");
        }
        return new MarkingWriteOffDispatch(row.GetBoolean(0), row.IsDBNull(1) ? null : row.GetGuid(1),
            row.IsDBNull(2) ? null : row.GetBoolean(2));
    }

    Task<bool> IInventoryMarkingWriteOffs.BeginDispatchAsync(Guid id, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await using var begin = Command(transaction, """
                UPDATE inventory_marking_write_off SET started = true WHERE id = $1 AND NOT started AND accepted IS NULL;
                """, id);
            return await begin.ExecuteNonQueryAsync(token) == 1;
        }, token);

    Task IInventoryMarkingWriteOffs.BindDocumentAsync(Guid id, Guid externalId, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await using var bind = Command(transaction, """
                UPDATE inventory_marking_write_off SET external_id = $2
                WHERE id = $1 AND started AND accepted IS NULL AND (external_id IS NULL OR external_id = $2)
                    AND NOT EXISTS (SELECT 1 FROM inventory_marking_write_off WHERE external_id = $2 AND id <> $1);
                """, id, externalId);
            if (await bind.ExecuteNonQueryAsync(token) != 1)
            {
                throw Failure(StatusCode.FailedPrecondition, "The external document does not belong to this write-off.");
            }
            return true;
        }, token);

    Task IInventoryMarkingWriteOffs.FinishAsync(Guid id, bool accepted, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await using var finish = Command(transaction, """
                UPDATE inventory_marking_write_off SET accepted = $2 WHERE id = $1 AND accepted IS NULL
                    AND (NOT $2 OR external_id IS NOT NULL) RETURNING actor, request;
                """, id, accepted);
            Guid actor;
            byte[] request;
            await using (var row = await finish.ExecuteReaderAsync(token))
            {
                if (!await row.ReadAsync(token))
                {
                    await row.CloseAsync();
                    await using var check = Command(transaction, "SELECT accepted FROM inventory_marking_write_off WHERE id = $1;", id);
                    return await check.ExecuteScalarAsync(token) is bool result && result == accepted
                        ? true : throw Failure(StatusCode.FailedPrecondition, "The write-off outcome conflicts with its existing state.");
                }
                actor = row.GetGuid(0);
                request = row.GetFieldValue<byte[]>(1);
            }
            if (!accepted)
            {
                await using var release = Command(transaction, """
                    WITH released_lots AS (DELETE FROM inventory_marking_write_off_lot WHERE write_off_id = $1)
                    DELETE FROM inventory_marking_write_off_code WHERE write_off_id = $1;
                    """, id);
                await release.ExecuteNonQueryAsync(token);
                await audit.AppendAsync(transaction, actor, "marking.write_off_rejected", id, token);
                return true;
            }

            await PostInTransactionAsync(transaction, actor, id, "write_off", request, null, null, async posting =>
            {
                var allocations = new List<StockAllocation>();
                await using (var take = Command(posting, """
                    DELETE FROM inventory_marking_write_off_lot WHERE write_off_id = $1 RETURNING lot_id, quantity_milli;
                    """, id))
                await using (var rows = await take.ExecuteReaderAsync(token))
                {
                    while (await rows.ReadAsync(token))
                    {
                        allocations.Add(new StockAllocation(rows.GetInt64(0), rows.GetInt64(1)));
                    }
                }
                if (allocations.Count == 0)
                {
                    throw Failure(StatusCode.FailedPrecondition, "The marking write-off has no reserved stock.");
                }
                foreach (var line in allocations)
                {
                    await AddMovementAsync(posting, id, line.Lot, -line.Quantity, token, identifiedMarking: true);
                }
            }, token, markingWriteOff: true);
            return true;
        }, token);
}
