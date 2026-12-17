using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeReturnsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 6;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_document
                DROP CONSTRAINT inventory_document_kind_check,
                ADD CONSTRAINT inventory_document_kind_check
                    CHECK (kind IN ('receipt', 'sale', 'reversal', 'customer_return', 'supplier_return')),
                ADD COLUMN return_of uuid REFERENCES inventory_document (id),
                ADD CHECK ((kind IN ('customer_return', 'supplier_return')) = (return_of IS NOT NULL));
            CREATE INDEX inventory_document_return_of ON inventory_document(return_of) WHERE return_of IS NOT NULL;
            INSERT INTO inventory_schema VALUES (6);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<DocumentReply> PostReturnAsync(Guid actor, Guid id, Guid original, bool customerReturn,
        SaleLineData[] lines, byte[] request, CancellationToken token) =>
        PostAsync(actor, id, customerReturn ? "customer_return" : "supplier_return", request, null, null,
            async transaction =>
            {
                if (customerReturn)
                {
                    await RequireUnmarkedReturnAsync(transaction, original, token);
                    await RequireNonCardDocumentAsync(transaction, original, token);
                    await RequireNoPendingCashReturnAsync(transaction, original, token);
                    await RequireNoPendingEgaisReturnAsync(transaction, original, Guid.Empty, token);
                }
                else
                {
                    await RequireNotEgaisIntakeAsync(transaction, original, token);
                }
                await ApplyReturnAsync(transaction, id, original, customerReturn, lines, token);
                if (customerReturn)
                {
                    await AdjustSaleBonusAsync(transaction, actor, id, original, reverseSale: false, token);
                }
            }, token, returnOf: original);

    private static async Task ApplyReturnAsync(NpgsqlTransaction transaction, Guid id, Guid original,
        bool customerReturn, SaleLineData[] lines, CancellationToken token)
    {
        if (customerReturn)
        {
            await RequireUnmarkedReversalAsync(transaction, original, token, lines);
        }
        await ApplyReturnLotsAsync(transaction, id, original, customerReturn, lines, token);
    }

    private static async Task ApplyReturnLotsAsync(NpgsqlTransaction transaction, Guid id, Guid original,
        bool customerReturn, SaleLineData[] lines, CancellationToken token)
    {
        foreach (var line in lines)
        {
            var lots = await ReadReturnLotsAsync(transaction, original, line.Product, customerReturn, token);
            if (lots.Count == 0)
            {
                throw Failure(StatusCode.FailedPrecondition, $"Product {line.Product} is not in the original document.");
            }

            if (line.Quantity % QuantityStep(lots[0].QuantityDecimals) != 0)
            {
                throw Failure(StatusCode.InvalidArgument,
                    $"The quantity does not match the measurement unit of product {line.Product}.");
            }

            var remaining = line.Quantity;
            foreach (var lot in lots)
            {
                var allocated = Math.Min(remaining, lot.Available);
                if (allocated == 0)
                {
                    continue;
                }

                await AddMovementAsync(transaction, id, lot.Id, customerReturn ? allocated : -allocated, token);
                remaining -= allocated;
                if (remaining == 0)
                {
                    break;
                }
            }

            if (remaining > 0)
            {
                throw Failure(StatusCode.FailedPrecondition,
                    $"The return exceeds the quantity still returnable for product {line.Product}.");
            }
        }
    }

    private static async Task CheckReturnSourceAsync(NpgsqlTransaction transaction, Guid original, string returnKind,
        CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT kind, EXISTS (SELECT 1 FROM inventory_document WHERE reverses = $1)
            FROM inventory_document WHERE id = $1;
            """, original);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The original document does not exist.");
        }

        var expected = returnKind == "customer_return" ? "sale" : "receipt";
        if (row.GetString(0) != expected || row.GetBoolean(1))
        {
            throw Failure(StatusCode.FailedPrecondition, $"The original document must be an active {expected}.");
        }
    }

    private static async Task<List<ReturnLot>> ReadReturnLotsAsync(NpgsqlTransaction transaction, Guid original,
        Guid product, bool customerReturn, CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT lot.id, COALESCE(unit.quantity_decimals, 3),
                GREATEST(0, CASE WHEN $3 THEN available.quantity ELSE LEAST(available.quantity,
                    (SELECT sum(quantity_milli) FROM inventory_movement WHERE lot_id = lot.id)) END)::bigint
            FROM inventory_movement AS m
            JOIN inventory_lot AS lot ON lot.id = m.lot_id
            JOIN inventory_product AS product ON product.id = lot.product_id
            LEFT JOIN inventory_measurement_unit AS unit ON unit.id = product.unit_id
            CROSS JOIN LATERAL (
                SELECT abs(m.quantity_milli) - COALESCE(sum(abs(moved.quantity_milli)), 0) AS quantity
                FROM inventory_document AS returned
                JOIN inventory_movement AS moved ON moved.document_id = returned.id AND moved.lot_id = m.lot_id
                WHERE returned.return_of = $1
                    AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = returned.id)
            ) AS available
            WHERE m.document_id = $1 AND lot.product_id = $2
            ORDER BY lot.id;
            """, original, product, customerReturn);

        var result = new List<ReturnLot>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            result.Add(new ReturnLot(rows.GetInt64(0), rows.GetInt32(1), rows.GetInt64(2)));
        }

        return result;
    }

    private sealed record ReturnLot(long Id, int QuantityDecimals, long Available);
}
