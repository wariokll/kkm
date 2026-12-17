using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeStockMovementsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 7;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_document
                DROP CONSTRAINT inventory_document_kind_check,
                ADD CONSTRAINT inventory_document_kind_check
                    CHECK (kind IN ('receipt', 'sale', 'reversal', 'customer_return', 'supplier_return', 'write_off', 'transfer'));
            ALTER TABLE inventory_lot ADD COLUMN transferred_from_lot_id bigint REFERENCES inventory_lot (id);
            INSERT INTO inventory_schema VALUES (7);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<DocumentReply> PostWriteOffAsync(Guid actor, Guid id, Guid warehouse, MovementLine[] lines,
        byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "write_off", request, null, null,
            transaction => ApplyOrdinaryWriteOffAsync(transaction, id, warehouse, lines, token), token);

    private static async Task ApplyOrdinaryWriteOffAsync(NpgsqlTransaction transaction, Guid id, Guid warehouse,
        MovementLine[] lines, CancellationToken token)
    {
        await using var marking = Command(transaction, """
            SELECT 1 FROM inventory_product WHERE id = ANY($1) AND marking_group_id > 0;
            """, (object)lines.Select(line => line.Item.Product).Distinct().ToArray());
        if (await marking.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "A marked product requires a GIS MT write-off.");
        }
        var allocations = await AllocateStockAsync(transaction, warehouse, lines, token);
        await using var regulated = Command(transaction, """
            SELECT 1 FROM inventory_lot WHERE id = ANY($1) AND egais_registration_id IS NOT NULL LIMIT 1;
            """, allocations.Select(item => item.Lot).ToArray());
        if (await regulated.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "A lot registered in EGAIS requires an EGAIS write-off act.");
        }
        foreach (var allocation in allocations)
        {
            await AddMovementAsync(transaction, id, allocation.Lot, -allocation.Quantity, token);
        }
    }

    public Task<DocumentReply> PostTransferAsync(Guid actor, Guid id, Guid source, Guid destination,
        MovementLine[] lines, byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "transfer", request, null, null, async transaction =>
        {
            await CheckReferenceExistsAsync(transaction, "inventory_warehouse", destination, token);
            var allocations = await AllocateStockAsync(transaction, source, lines, token);
            foreach (var allocation in allocations)
            {
                await AddMovementAsync(transaction, id, allocation.Lot, -allocation.Quantity, token);
                await using var receive = Command(transaction, """
                    INSERT INTO inventory_lot (receipt_id, warehouse_id, product_id, unit_cost_kopecks,
                        expiration_date, transferred_from_lot_id, egais_registration_id, egais_form2_id,
                        egais_alcohol_code, egais_waybill_line)
                    SELECT receipt_id, $2, product_id, unit_cost_kopecks, expiration_date, id,
                        egais_registration_id, egais_form2_id, egais_alcohol_code, egais_waybill_line
                    FROM inventory_lot WHERE id = $1 RETURNING id;
                    """, allocation.Lot, destination);
                var newLot = (long)(await receive.ExecuteScalarAsync(token))!;
                await AddMovementAsync(transaction, id, newLot, allocation.Quantity, token);
            }
        }, token);

    internal static async Task<List<StockAllocation>> AllocateStockAsync(NpgsqlTransaction transaction, Guid warehouse,
        MovementLine[] lines, CancellationToken token, bool trackedMarkingLots = false)
    {
        var items = lines.Select(line => line.Item).ToArray();
        await CheckStockLinesAsync(transaction, warehouse, items, token);
        var products = items.Select(item => item.Product).Distinct().ToArray();
        var available = await ReadAllocationLotsAsync(transaction, warehouse, products, token, trackedMarkingLots);
        var allocations = new List<StockAllocation>();
        foreach (var product in lines.GroupBy(line => line.Item.Product))
        {
            var lots = available[product.Key];
            var reserved = new Dictionary<long, long>();
            // Explicit selections reserve their quantities before any line draws from the FIFO queue.
            foreach (var line in product.OrderBy(line => line.LotId == 0))
            {
                var remaining = line.Item.Quantity;
                var eligible = line.LotId == 0 ? lots : lots.Where(lot => lot.Id == line.LotId);
                foreach (var lot in eligible)
                {
                    var alreadyReserved = reserved.GetValueOrDefault(lot.Id);
                    var quantity = Math.Min(remaining, lot.Quantity - alreadyReserved);
                    if (quantity == 0)
                    {
                        continue;
                    }

                    reserved[lot.Id] = alreadyReserved + quantity;
                    remaining -= quantity;
                    if (remaining == 0)
                    {
                        break;
                    }
                }

                if (remaining > 0)
                {
                    throw Failure(StatusCode.FailedPrecondition, $"Insufficient stock for product {product.Key} in the requested lots.");
                }
            }

            foreach (var lot in lots)
            {
                if (reserved.TryGetValue(lot.Id, out var quantity))
                {
                    allocations.Add(new StockAllocation(lot.Id, quantity));
                }
            }
        }

        return allocations;
    }

    private static async Task<ILookup<Guid, AvailableLot>> ReadAllocationLotsAsync(NpgsqlTransaction transaction,
        Guid warehouse, Guid[] products, CancellationToken token, bool trackedMarkingLots)
    {
        // Aggregate only movements of lots selected from the requested warehouse and products.
        await using var query = Command(transaction, """
            SELECT lot.product_id, lot.id, balance.quantity::bigint
            FROM inventory_lot AS lot
            CROSS JOIN LATERAL (
                SELECT sum(m.quantity_milli) - COALESCE((SELECT sum(quantity_milli)
                    FROM inventory_egais_write_off_claim WHERE lot_id = lot.id), 0)
                    - COALESCE((SELECT sum(quantity_milli)
                        FROM inventory_marked_sale_lot WHERE lot_id = lot.id), 0)
                    - COALESCE((SELECT sum(quantity_milli)
                        FROM inventory_marking_write_off_lot WHERE lot_id = lot.id), 0) AS quantity
                FROM inventory_movement AS m WHERE m.lot_id = lot.id
            ) AS balance
            WHERE lot.warehouse_id = $1 AND lot.product_id = ANY($2) AND balance.quantity > 0
                AND ($3 = EXISTS (SELECT 1 FROM inventory_marking_receipt_lot WHERE lot_id = lot.id))
            ORDER BY lot.product_id, lot.id;
            """, warehouse, products, trackedMarkingLots);
        var lots = new List<AvailableLot>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            lots.Add(new AvailableLot(rows.GetGuid(0), rows.GetInt64(1), rows.GetInt64(2)));
        }

        return lots.ToLookup(lot => lot.Product);
    }

    private sealed record AvailableLot(Guid Product, long Id, long Quantity);

    internal sealed record StockAllocation(long Lot, long Quantity);
}
