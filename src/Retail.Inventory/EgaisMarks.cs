using System.Data;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeEgaisMarksAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 20;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            ALTER TABLE inventory_product ADD COLUMN requires_egais_mark boolean NOT NULL DEFAULT false;
            CREATE TABLE inventory_egais_mark (
                code text PRIMARY KEY,
                receipt_id uuid NOT NULL REFERENCES inventory_document(id),
                waybill_line text NOT NULL,
                participant text NOT NULL,
                needs_review boolean NOT NULL DEFAULT false
            );
            CREATE INDEX inventory_egais_mark_line ON inventory_egais_mark(receipt_id, waybill_line);
            CREATE INDEX inventory_egais_lot_line ON inventory_lot(receipt_id, egais_waybill_line) WHERE egais_registration_id IS NOT NULL;
            INSERT INTO inventory_schema VALUES (20);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    async Task IInventoryEgaisReceipts.RecordMarksAsync(NpgsqlTransaction transaction, Guid receipt, string participant,
        IReadOnlyList<EgaisReceiptMarks> positions, bool historical, CancellationToken token)
    {
        if (positions.Count == 0)
        {
            return;
        }
        await using var gate = Command(transaction, LockWrites);
        await gate.ExecuteNonQueryAsync(token);
        foreach (var position in positions)
        {
            var duplicate = historical ? "DO UPDATE SET needs_review = true" : "DO NOTHING";
            await using var insert = Command(transaction, $"""
                INSERT INTO inventory_egais_mark(code, receipt_id, waybill_line, participant, needs_review)
                SELECT code, $2, $3, $4, $5 FROM unnest($1::text[]) AS marks(code)
                ON CONFLICT(code) {duplicate};
                """, position.Codes, receipt, position.WaybillLine, participant, position.NeedsReview);
            if (await insert.ExecuteNonQueryAsync(token) != position.Codes.Length)
            {
                throw Failure(StatusCode.AlreadyExists, "An EGAIS mark is already linked to a different receipt.");
            }
        }

        await using var classify = Command(transaction, """
            UPDATE inventory_product SET requires_egais_mark = true WHERE id = ANY($1) AND NOT requires_egais_mark;
            """, positions.Select(position => position.ProductId).Distinct().ToArray());
        await classify.ExecuteNonQueryAsync(token);
    }

    private static async Task RequireSaleWithoutEgaisMarksAsync(NpgsqlTransaction transaction, SaleLineData[] lines, CancellationToken token)
    {
        await using var check = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_product WHERE id = ANY($1) AND requires_egais_mark);
            """, lines.Select(line => line.Product).ToArray());
        if (await check.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.FailedPrecondition, "A product in the receipt requires EGAIS mark verification and registration.");
        }
    }

    public async Task<CheckEgaisMarksReply> CheckEgaisMarksAsync(Guid warehouse, IReadOnlyList<(string Code, Guid? Product)> input,
        CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        return await ReadEgaisMarksAsync(snapshot, warehouse, input, Guid.Empty, token);
    }

    private static async Task<CheckEgaisMarksReply> ReadEgaisMarksAsync(NpgsqlTransaction snapshot, Guid warehouse,
        IReadOnlyList<(string Code, Guid? Product)> input, Guid reservationId, CancellationToken token)
    {
        await CheckReferenceExistsAsync(snapshot, "inventory_warehouse", warehouse, token);
        await using var query = Command(snapshot, """
            WITH selected AS (
                SELECT mark.* FROM inventory_egais_mark mark WHERE code = ANY($1)
            ), origins AS (
                SELECT DISTINCT receipt_id, waybill_line FROM selected
            ), balances AS (
                SELECT lot.receipt_id, lot.egais_waybill_line, lot.warehouse_id, sum(m.quantity_milli) AS quantity,
                    bool_or(m.quantity_milli < 0 AND doc.kind <> 'transfer'
                        AND (doc.kind <> 'reversal' OR COALESCE(reversed.kind, '') <> 'transfer')
                        AND m.quantity_milli <> -1000 * (
                            (SELECT count(*) FROM inventory_egais_mark_sale sold WHERE sold.sale_id = m.document_id AND sold.lot_id = m.lot_id)
                            + (SELECT count(*) FROM inventory_egais_write_off_mark retired
                                WHERE retired.posted_document_id = m.document_id AND retired.lot_id = m.lot_id))) AS unattributed
                FROM origins
                JOIN inventory_lot lot ON lot.receipt_id = origins.receipt_id AND lot.egais_waybill_line = origins.waybill_line
                    AND lot.egais_registration_id IS NOT NULL
                JOIN inventory_movement m ON m.lot_id = lot.id
                JOIN inventory_document doc ON doc.id = m.document_id
                LEFT JOIN inventory_document reversed ON reversed.id = doc.reverses
                GROUP BY lot.receipt_id, lot.egais_waybill_line, lot.warehouse_id
            ), totals AS (
                SELECT receipt_id, egais_waybill_line,
                    sum(quantity) AS total, count(*) FILTER (WHERE quantity > 0) AS warehouses,
                    bool_or(quantity > 0 AND warehouse_id = $2) AS at_requested, bool_or(unattributed) AS unattributed
                FROM balances
                GROUP BY receipt_id, egais_waybill_line
            ), counts AS (
                SELECT mark.receipt_id, mark.waybill_line, count(*) FILTER (WHERE sold.code IS NULL AND retired.code IS NULL) * 1000 AS expected
                FROM origins JOIN inventory_egais_mark mark USING (receipt_id, waybill_line)
                LEFT JOIN inventory_egais_mark_sale sold ON sold.code = mark.code AND sold.returned_by IS NULL
                LEFT JOIN inventory_egais_write_off_mark retired ON retired.code = mark.code AND retired.posted_document_id IS NOT NULL
                GROUP BY mark.receipt_id, mark.waybill_line
            )
            SELECT s.code, original.product_id, original.egais_form2_id, original.egais_alcohol_code, s.participant,
                CASE WHEN retired.posted_document_id IS NOT NULL THEN 9
                    WHEN sold.code IS NOT NULL THEN 8
                    WHEN COALESCE(total.total, 0) = 0 THEN 6
                    WHEN s.needs_review OR total.unattributed OR total.total <> counts.expected OR total.warehouses <> 1 THEN 5
                    WHEN NOT total.at_requested THEN 4
                    WHEN retired.code IS NOT NULL OR EXISTS (SELECT 1 FROM inventory_egais_reserved_mark claim
                        JOIN inventory_egais_sale_reservation reservation ON reservation.reservation_id = claim.reservation_id
                        WHERE claim.code = s.code AND claim.reservation_id <> $3
                            AND reservation.expires_at > statement_timestamp()) THEN 7 ELSE 1 END
            FROM selected s
            JOIN inventory_lot original ON original.receipt_id = s.receipt_id AND original.egais_waybill_line = s.waybill_line
                AND original.transferred_from_lot_id IS NULL
            JOIN counts ON counts.receipt_id = s.receipt_id AND counts.waybill_line = s.waybill_line
            LEFT JOIN totals total ON total.receipt_id = s.receipt_id AND total.egais_waybill_line = s.waybill_line
            LEFT JOIN inventory_egais_mark_sale sold ON sold.code = s.code AND sold.returned_by IS NULL
            LEFT JOIN inventory_egais_write_off_mark retired ON retired.code = s.code;
            """, input.Select(scan => scan.Code).ToArray(), warehouse, reservationId);
        await using var rows = await query.ExecuteReaderAsync(token);
        var known = new Dictionary<string, EgaisMarkCheck>(StringComparer.Ordinal);
        while (await rows.ReadAsync(token))
        {
            var result = new EgaisMarkCheck
            {
                Code = rows.GetString(0), ProductId = rows.GetGuid(1).ToString(), Form2Id = rows.GetString(2),
                AlcoholCode = rows.GetString(3), ParticipantId = rows.GetString(4), Status = (EgaisMarkStatus)rows.GetInt32(5)
            };
            known.Add(result.Code, result);
        }
        var reply = new CheckEgaisMarksReply();
        foreach (var scan in input)
        {
            var mark = known.GetValueOrDefault(scan.Code) ?? new EgaisMarkCheck { Code = scan.Code, Status = EgaisMarkStatus.Unknown };
            if (mark.Status == EgaisMarkStatus.Available && scan.Product is { } expected && mark.ProductId != expected.ToString())
            {
                mark.Status = EgaisMarkStatus.WrongProduct;
            }
            reply.Marks.Add(mark);
        }
        return reply;
    }
}
