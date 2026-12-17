using System.Data;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeInventoryCountsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 8;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_document
                DROP CONSTRAINT inventory_document_kind_check,
                ADD CONSTRAINT inventory_document_kind_check CHECK (kind IN
                    ('receipt', 'sale', 'reversal', 'customer_return', 'supplier_return', 'write_off', 'transfer', 'inventory_count'));
            CREATE TABLE inventory_count (
                document_id uuid PRIMARY KEY REFERENCES inventory_document (id),
                warehouse_id uuid NOT NULL REFERENCES inventory_warehouse (id)
            );
            CREATE TABLE inventory_count_line (
                document_id uuid NOT NULL REFERENCES inventory_count (document_id),
                line_number integer NOT NULL,
                product_id uuid NOT NULL REFERENCES inventory_product (id),
                lot_id bigint REFERENCES inventory_lot (id),
                book_quantity_milli bigint NOT NULL CHECK (book_quantity_milli >= 0),
                counted_quantity_milli bigint NOT NULL CHECK (counted_quantity_milli >= 0),
                PRIMARY KEY (document_id, line_number)
            );
            INSERT INTO inventory_schema VALUES (8);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public async Task<InventorySnapshot> GetInventorySnapshotAsync(Guid warehouse, Guid product, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await CheckReferenceExistsAsync(snapshot, "inventory_warehouse", warehouse, token);
        await CheckReferenceExistsAsync(snapshot, "inventory_product", product, token);
        var (epoch, revision) = await ReadCountRevisionAsync(snapshot, warehouse, product, token);
        var lots = await ReadLotsAsync(connection, snapshot, warehouse, product, token);
        return new InventorySnapshot { Balance = BuildBalance(lots), CacheEpoch = epoch.ToString(), Revision = revision };
    }

    public Task<DocumentReply> PostInventoryCountAsync(Guid actor, Guid id, Guid warehouse, Guid epoch, CountLine[] lines,
        byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "inventory_count", request, null, null, async transaction =>
        {
            await RequireOrdinaryStockProductsAsync(transaction, lines.Select(line => line.Product), token);
            await CheckStockLinesAsync(transaction, warehouse,
                lines.Select(line => new SaleLineData(line.Product, line.CountedQuantity)).ToArray(), token);
            await using var start = Command(transaction,
                "INSERT INTO inventory_count (document_id, warehouse_id) VALUES ($1, $2);", id, warehouse);
            await start.ExecuteNonQueryAsync(token);

            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                var (actualEpoch, revision) = await ReadCountRevisionAsync(transaction, warehouse, line.Product, token);
                if (epoch != actualEpoch || line.ExpectedRevision != revision)
                {
                    throw Failure(StatusCode.Aborted, $"Stock changed after the count snapshot for product {line.Product}.");
                }

                var lots = await ReadLotsAsync(transaction.Connection!, transaction, warehouse, line.Product, token);
                if (line.LotId != 0)
                {
                    lots = lots.Where(lot => lot.Id == line.LotId).ToList();
                    if (lots.Count == 0)
                    {
                        throw Failure(StatusCode.FailedPrecondition, $"Lot {line.LotId} has no stock for this product and warehouse.");
                    }
                }

                var bookQuantity = lots.Sum(lot => lot.Quantity);
                await ApplyCountDifferenceAsync(transaction, id, warehouse, line, lots, line.CountedQuantity - bookQuantity, token);
                await using var store = Command(transaction, """
                    INSERT INTO inventory_count_line (document_id, line_number, product_id, lot_id,
                        book_quantity_milli, counted_quantity_milli)
                    VALUES ($1, $2, $3, NULLIF($4, 0), $5, $6);
                    """, id, index, line.Product, line.LotId, bookQuantity, line.CountedQuantity);
                await store.ExecuteNonQueryAsync(token);
            }
        }, token);

    public async Task<InventoryCount> GetInventoryCountAsync(Guid document, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT counts.warehouse_id, reversal.id, line.product_id, COALESCE(line.lot_id, 0),
                line.book_quantity_milli, line.counted_quantity_milli
            FROM inventory_count AS counts JOIN inventory_count_line AS line USING (document_id)
            LEFT JOIN inventory_document AS reversal ON reversal.reverses = counts.document_id
            WHERE counts.document_id = $1 ORDER BY line.line_number;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = document });
        await using var rows = await query.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The inventory count does not exist.");
        }

        var reply = new InventoryCount
        {
            DocumentId = document.ToString(), WarehouseId = rows.GetGuid(0).ToString(),
            ReversedByDocumentId = rows.IsDBNull(1) ? "" : rows.GetGuid(1).ToString()
        };
        do
        {
            reply.Lines.Add(new InventoryCountResultLine
            {
                ProductId = rows.GetGuid(2).ToString(), LotId = rows.GetInt64(3),
                BookQuantityMilli = rows.GetInt64(4), CountedQuantityMilli = rows.GetInt64(5)
            });
        } while (await rows.ReadAsync(token));

        return reply;
    }

    private static async Task ApplyCountDifferenceAsync(NpgsqlTransaction transaction, Guid document, Guid warehouse,
        CountLine line, List<LotBalance> lots, long difference, CancellationToken token)
    {
        if (difference > 0)
        {
            // A whole-product count cannot assign a surplus to an untraced lot if the scope
            // also includes packages/source lines. A selected ordinary lot is independent.
            if (lots.Any(lot => lot.Egais is not null || lot.HasPackageTrace))
                throw Failure(StatusCode.FailedPrecondition, "A surplus involving tracked stock requires a specialized document.");
            var lotId = line.LotId;
            if (lotId == 0)
            {
                if (line.SurplusUnitCost is not { } cost)
                {
                    throw Failure(StatusCode.InvalidArgument, "Specify the unit cost for a newly discovered lot.");
                }

                lotId = await CreateLotAsync(transaction, document, warehouse, line.Product, cost, line.SurplusExpiration, token);
            }

            await AddMovementAsync(transaction, document, lotId, difference, token);
        }
        else if (difference < 0)
        {
            // AddMovementAsync enforces package traceability and live reservations on the
            // exact FIFO lots under this transaction. It rejects the whole count on conflict.
            var remaining = -difference;
            foreach (var lot in lots)
            {
                var removed = Math.Min(remaining, lot.Quantity);
                if (lot.Egais is not null)
                    throw Failure(StatusCode.FailedPrecondition, "A shortage involving EGAIS stock requires a specialized document.");
                await AddMovementAsync(transaction, document, lot.Id, -removed, token);
                remaining -= removed;
                if (remaining == 0)
                {
                    break;
                }
            }
        }
    }

    private static async Task<(Guid Epoch, long Revision)> ReadCountRevisionAsync(NpgsqlTransaction transaction,
        Guid warehouse, Guid product, CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT epoch, COALESCE((SELECT revision FROM inventory_stock_change WHERE warehouse_id = $1 AND product_id = $2), 0)
            FROM inventory_stock_epoch;
            """, warehouse, product);
        await using var row = await query.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return (row.GetGuid(0), row.GetInt64(1));
    }
}

internal sealed record CountLine(Guid Product, long CountedQuantity, long ExpectedRevision, long LotId,
    long? SurplusUnitCost, DateOnly? SurplusExpiration);
