using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    [Authorize(Roles = ReadRoles)]
    public override Task<StockExpiryReply> GetStockExpiry(GetStockExpiryRequest request, ServerCallContext context)
    {
        if (request.Scope is not (StockExpiryScope.AllAccountedLots or StockExpiryScope.WithoutPackageTrace
            or StockExpiryScope.MarkingTrackedLots or StockExpiryScope.EgaisReferencedLots))
        {
            throw Invalid("Choose an explicit stock expiry scope.");
        }

        return inventory.GetStockExpiryAsync(RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.ProductId, "product_id"), Date(request.OperationalDate, "operational_date"),
            request.Scope, context.CancellationToken);
    }
}

internal sealed partial class PostgresInventory
{
    // Expressions shared by the read-only total and drill-down views. The caller supplies alias lot.
    private const string ExpiryFreeQuantitySql = """
        GREATEST(
            COALESCE((SELECT sum(quantity_milli) FROM inventory_movement WHERE lot_id = lot.id), 0)
            - COALESCE((SELECT sum(held.quantity_milli) FROM (
                SELECT quantity_milli FROM inventory_egais_write_off_claim WHERE lot_id = lot.id
                UNION ALL SELECT quantity_milli FROM inventory_marked_sale_lot WHERE lot_id = lot.id
                UNION ALL SELECT quantity_milli FROM inventory_marking_write_off_lot WHERE lot_id = lot.id
            ) AS held), 0), 0)
        """;

    // Raw EGAIS marks hold the source line, not a particular derived lot.
    private const string ExpiryEgaisSourceHoldSql = """
        EXISTS (
            SELECT 1 FROM inventory_egais_mark AS mark
            JOIN inventory_egais_reserved_mark AS claim ON claim.code = mark.code
            JOIN inventory_egais_sale_reservation AS active ON active.reservation_id = claim.reservation_id
            WHERE mark.receipt_id = lot.receipt_id AND mark.waybill_line = lot.egais_waybill_line
                AND active.expires_at > statement_timestamp()
        )
        """;

    public async Task<StockExpiryReply> GetStockExpiryAsync(Guid warehouse, Guid product, DateOnly operationalDate,
        StockExpiryScope scope, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        // A single statement reads stock and all holds at one MVCC snapshot. Dates classify that snapshot,
        // not an historical stock ledger and not a verification of any particular package.
        await using var query = new NpgsqlCommand($$"""
            WITH selected AS (
                SELECT lot.id, lot.receipt_id, lot.egais_waybill_line, lot.expiration_date
                FROM inventory_lot AS lot
                WHERE lot.warehouse_id = $1 AND lot.product_id = $2
                    AND ($4 = 1 OR $4 = CASE WHEN lot.egais_registration_id IS NOT NULL THEN 4
                        WHEN EXISTS (SELECT 1 FROM inventory_marking_receipt_lot AS traced WHERE traced.lot_id = lot.id) THEN 3
                        ELSE 2 END)
            ), free_stock AS (
                SELECT lot.expiration_date, {{ExpiryFreeQuantitySql}} AS quantity,
                    {{ExpiryEgaisSourceHoldSql}} AS source_line_held
                FROM selected AS lot
            )
            SELECT EXISTS (SELECT 1 FROM inventory_warehouse WHERE id = $1),
                EXISTS (SELECT 1 FROM inventory_product WHERE id = $2),
                COALESCE(sum(quantity) FILTER (WHERE NOT source_line_held AND expiration_date >= $3), 0)::bigint,
                COALESCE(sum(quantity) FILTER (WHERE NOT source_line_held AND expiration_date < $3), 0)::bigint,
                COALESCE(sum(quantity) FILTER (WHERE NOT source_line_held AND expiration_date IS NULL), 0)::bigint,
                COALESCE(sum(quantity) FILTER (WHERE source_line_held), 0)::bigint
            FROM free_stock;
            """, connection);
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = warehouse });
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = product });
        query.Parameters.Add(new NpgsqlParameter<DateOnly> { TypedValue = operationalDate });
        query.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)scope });
        await using var row = await query.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        if (!row.GetBoolean(0) || !row.GetBoolean(1))
        {
            throw Failure(StatusCode.NotFound, "The warehouse or product does not exist.");
        }

        return new StockExpiryReply
        {
            OperationalDate = FormatDate(operationalDate), Scope = scope,
            DatedNotExpiredQuantityMilli = row.GetInt64(2), ExpiredQuantityMilli = row.GetInt64(3),
            UndatedQuantityMilli = row.GetInt64(4), EgaisSourceLineHeldQuantityMilli = row.GetInt64(5)
        };
    }
}
