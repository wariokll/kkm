using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed record EgaisSaleConfirmation(Guid ReservationId, string FiscalRegister, int FiscalShift, int FiscalDocument,
    (string Code, Guid? Product)[] Marks);

internal sealed partial class PostgresInventory
{
    private static async Task InitializeEgaisMarkSalesAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 23;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            CREATE TABLE inventory_egais_mark_sale (
                code text NOT NULL REFERENCES inventory_egais_mark(code),
                sale_id uuid NOT NULL REFERENCES inventory_document(id),
                reservation_id uuid NOT NULL REFERENCES inventory_egais_sale_cheque(reservation_id),
                lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                PRIMARY KEY (code)
            );
            CREATE INDEX inventory_egais_mark_sale_document_lot ON inventory_egais_mark_sale(sale_id, lot_id);
            CREATE INDEX inventory_egais_mark_sale_reservation ON inventory_egais_mark_sale(reservation_id);
            INSERT INTO inventory_schema VALUES (23);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    private static async Task ApplyEgaisSaleAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid register,
        Guid warehouse, SaleLineData[] lines, RegisterSalePricing pricing, EgaisSaleConfirmation confirmation, CancellationToken token)
    {
        var reservationId = confirmation.ReservationId;
        var stored = await ReadEgaisChequeAsync(transaction, actor, receipt, register, reservationId, token);
        if (stored?.Cheque is not { Status: EgaisSaleChequeStatus.Signed, StockPosted: false,
                CancellationStatus: EgaisSaleChequeStatus.Unspecified })
        {
            throw Failure(StatusCode.FailedPrecondition, "The sale requires a signed EGAIS cheque for this receipt.");
        }
        var signed = SubmitEgaisSaleChequeRequest.Parser.ParseFrom(stored.Request);
        if (signed.FiscalRegisterNumber != confirmation.FiscalRegister || signed.FiscalShiftNumber != confirmation.FiscalShift
            || signed.FiscalDocumentNumber != confirmation.FiscalDocument || signed.Pricing.PriceTypeId != pricing.PriceTypeId
            || !signed.Pricing.Lines.OrderBy(line => line.ProductId, StringComparer.Ordinal)
                .SequenceEqual(pricing.Lines.OrderBy(line => line.ProductId, StringComparer.Ordinal)))
        {
            throw Failure(StatusCode.FailedPrecondition, "The fiscal document number, shift and prices must match the signed EGAIS cheque.");
        }
        var held = await ReadEgaisReservationAsync(transaction, actor, receipt, register, reservationId, token);
        if (held is not { Active: true })
        {
            throw Failure(StatusCode.FailedPrecondition, "The EGAIS checkout has no active reservation.");
        }
        var reservation = ReserveEgaisSaleRequest.Parser.ParseFrom(held.Request);
        RequireSameEgaisReservation(reservation, warehouse, lines, confirmation.Marks);

        await RequireEgaisMarkCountAsync(transaction, lines, confirmation.Marks, token);
        var checkedMarks = await ReadEgaisMarksAsync(transaction, warehouse, confirmation.Marks, reservationId, token);
        if (checkedMarks.Marks.Any(mark => mark.Status != EgaisMarkStatus.Available))
        {
            throw Failure(StatusCode.FailedPrecondition, "Stock no longer identifies all of the marks on the signed EGAIS cheque.");
        }
        var markedProducts = confirmation.Marks.Select(scan => scan.Product!.Value).ToHashSet();
        var ordinary = lines.Where(line => !markedProducts.Contains(line.Product)).ToArray();
        if (ordinary.Length != 0)
        {
            await ApplySaleAsync(transaction, receipt, warehouse, ordinary, token);
        }
        var allocations = await RecordEgaisMarkSalesAsync(transaction, warehouse, receipt, reservationId, confirmation.Marks.Length, token);
        foreach (var allocation in allocations)
        {
            await AddMovementAsync(transaction, receipt, allocation.Key, -1000L * allocation.Value, token, identifiedEgaisSale: true);
        }
        await using var finish = Command(transaction, """
            UPDATE inventory_egais_sale_reservation SET expires_at = statement_timestamp() WHERE reservation_id = $1;
            """, reservationId);
        await finish.ExecuteNonQueryAsync(token);
    }

    private static void RequireSameEgaisReservation(ReserveEgaisSaleRequest reservation, Guid warehouse, SaleLineData[] lines,
        (string Code, Guid? Product)[] marks)
    {
        if (Guid.Parse(reservation.WarehouseId) != warehouse || !lines.OrderBy(line => line.Product).SequenceEqual(
                reservation.Lines.Select(line => new SaleLineData(Guid.Parse(line.ProductId), line.QuantityMilli)).OrderBy(line => line.Product))
            || !marks.OrderBy(mark => mark.Code, StringComparer.Ordinal)
                .SequenceEqual(reservation.Marks.Select(mark => (mark.Code, (Guid?)Guid.Parse(mark.ProductId)))))
        {
            throw Failure(StatusCode.FailedPrecondition, "The sale must use the warehouse, products and marks of the signed reservation.");
        }
    }

    private static async Task<Dictionary<long, int>> RecordEgaisMarkSalesAsync(NpgsqlTransaction transaction, Guid warehouse,
        Guid receipt, Guid reservation, int count, CancellationToken token)
    {
        await using var allocate = Command(transaction, """
            WITH requested AS (
                SELECT m.code, m.receipt_id, m.waybill_line,
                    row_number() OVER (PARTITION BY m.receipt_id, m.waybill_line ORDER BY m.code COLLATE "C") AS unit
                FROM inventory_egais_reserved_mark claim JOIN inventory_egais_mark m ON m.code = claim.code
                WHERE claim.reservation_id = $1
            ), origins AS (
                SELECT DISTINCT receipt_id, waybill_line FROM requested
            ), balances AS (
                SELECT lot.receipt_id, lot.egais_waybill_line AS waybill_line, lot.id,
                    (sum(m.quantity_milli) - COALESCE((SELECT sum(quantity_milli) FROM inventory_egais_write_off_claim WHERE lot_id = lot.id), 0)) / 1000 AS units
                FROM origins
                JOIN inventory_lot lot ON lot.receipt_id = origins.receipt_id AND lot.egais_waybill_line = origins.waybill_line
                JOIN inventory_movement m ON m.lot_id = lot.id
                WHERE lot.warehouse_id = $2
                GROUP BY lot.receipt_id, lot.egais_waybill_line, lot.id
                HAVING sum(m.quantity_milli) >= 1000 AND mod(sum(m.quantity_milli), 1000) = 0
            ), ranked AS (
                SELECT *, sum(units) OVER (PARTITION BY receipt_id, waybill_line ORDER BY id) AS last_unit FROM balances
            )
            INSERT INTO inventory_egais_mark_sale(code, sale_id, reservation_id, lot_id)
            SELECT requested.code, $3, $1, ranked.id FROM requested
            JOIN ranked USING (receipt_id, waybill_line)
            WHERE requested.unit > ranked.last_unit - ranked.units AND requested.unit <= ranked.last_unit
            RETURNING lot_id;
            """, reservation, warehouse, receipt);
        var quantities = new Dictionary<long, int>();
        await using var rows = await allocate.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var lot = rows.GetInt64(0);
            quantities[lot] = quantities.GetValueOrDefault(lot) + 1;
        }
        if (quantities.Values.Sum() != count)
        {
            throw Failure(StatusCode.FailedPrecondition, "The reserved marks do not have enough whole bottles in their original lots.");
        }
        return quantities;
    }

    private static async Task RequireUnmarkedReversalAsync(NpgsqlTransaction transaction, Guid original, CancellationToken token,
        SaleLineData[]? lines = null)
    {
        await using var check = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_egais_mark_sale sold JOIN inventory_lot lot ON lot.id = sold.lot_id
                WHERE (sold.sale_id = $1 OR sold.returned_by = $1) AND ($2 OR lot.product_id = ANY($3)));
            """, original, lines is null, lines?.Select(line => line.Product).ToArray() ?? Array.Empty<Guid>());
        if (await check.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.FailedPrecondition, "A sale that used EGAIS marks requires the EGAIS return workflow.");
        }
    }
}
