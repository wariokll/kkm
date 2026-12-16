using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task<Dictionary<long, int>> CheckEgaisReturnAsync(NpgsqlTransaction transaction, Guid original,
        SubmitRegisterReturnRequest receipt, SaleLineData[] lines, CancellationToken token)
    {
        var sale = await ReadOriginalEgaisSaleAsync(transaction, original, token)
            ?? throw Failure(StatusCode.FailedPrecondition, "The original receipt has no posted EGAIS sale.");
        await CheckEgaisReturnAmountsAsync(transaction, original, sale, receipt, lines, token);

        var markedProducts = sale.EgaisConfirmation.Marks.Select(mark => Guid.Parse(mark.ProductId)).ToHashSet();
        var expected = lines.Where(line => markedProducts.Contains(line.Product)).ToDictionary(line => line.Product, line => line.Quantity);
        var marks = receipt.EgaisConfirmation.Marks.ToDictionary(mark => mark.Code, mark => Guid.Parse(mark.ProductId), StringComparer.Ordinal);
        var quantities = marks.Values.GroupBy(product => product).ToDictionary(group => group.Key, group => 1000L * group.Count());
        if (expected.Count != quantities.Count || expected.Any(line => quantities.GetValueOrDefault(line.Key) != line.Value))
        {
            throw Failure(StatusCode.FailedPrecondition, "The return must include one original mark per returned bottle.");
        }

        await using var find = Command(transaction, """
            SELECT sold.code, lot.product_id, sold.lot_id FROM inventory_egais_mark_sale sold JOIN inventory_lot lot ON lot.id = sold.lot_id
            WHERE sold.sale_id = $1 AND sold.code = ANY($2) AND sold.returned_by IS NULL;
            """, original, marks.Keys.ToArray());
        var allocations = new Dictionary<long, int>();
        await using var rows = await find.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (marks[rows.GetString(0)] != rows.GetGuid(1))
            {
                throw Failure(StatusCode.FailedPrecondition, "A return mark must identify its original product.");
            }
            var lot = rows.GetInt64(2);
            allocations[lot] = allocations.GetValueOrDefault(lot) + 1;
        }
        if (allocations.Values.Sum() != marks.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "A mark is missing from this sale or has already been returned.");
        }
        return allocations;
    }

    private static async Task<SubmitRegisterSaleRequest?> ReadOriginalEgaisSaleAsync(NpgsqlTransaction transaction, Guid original,
        CancellationToken token)
    {
        await using var read = Command(transaction, """
            SELECT doc.request FROM inventory_document doc
            WHERE doc.id = $1 AND EXISTS (SELECT 1 FROM inventory_egais_mark_sale sold WHERE sold.sale_id = doc.id);
            """, original);
        return await read.ExecuteScalarAsync(token) is byte[] data ? SubmitRegisterSaleRequest.Parser.ParseFrom(data) : null;
    }

    private static async Task CheckEgaisReturnAmountsAsync(NpgsqlTransaction transaction, Guid original, SubmitRegisterSaleRequest sale,
        SubmitRegisterReturnRequest receipt, SaleLineData[] lines, CancellationToken token)
    {
        var amount = await ReadRegisterReturnAmountsAsync(transaction, original, sale, lines, receipt.EgaisConfirmation, token);
        if (receipt.TotalKopecks != amount.Total || receipt.VatKopecks != amount.Vat
            || receipt.DiscountKopecks != amount.Discount || receipt.BonusPaymentKopecks != amount.Bonus)
        {
            throw Failure(StatusCode.FailedPrecondition, "Return amounts must match the original EGAIS receipt and returned quantities.");
        }
    }

    private static async Task ApplyEgaisReturnAsync(NpgsqlTransaction transaction, Guid id, Guid original, SubmitRegisterReturnRequest receipt,
        SaleLineData[] lines, CancellationToken token)
    {
        var allocations = await CheckEgaisReturnAsync(transaction, original, receipt, lines, token);
        var markedProducts = receipt.EgaisConfirmation.Marks.Select(mark => Guid.Parse(mark.ProductId)).ToHashSet();
        await ApplyReturnLotsAsync(transaction, id, original, customerReturn: true,
            lines.Where(line => !markedProducts.Contains(line.Product)).ToArray(), token);
        foreach (var (lot, count) in allocations)
        {
            await AddMovementAsync(transaction, id, lot, 1000L * count, token);
        }
        await using var finish = Command(transaction, """
            UPDATE inventory_egais_mark_sale SET returned_by = $1
            WHERE sale_id = $2 AND code = ANY($3) AND returned_by IS NULL;
            """, id, original, receipt.EgaisConfirmation.Marks.Select(mark => mark.Code).ToArray());
        if (await finish.ExecuteNonQueryAsync(token) != receipt.EgaisConfirmation.Marks.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "All EGAIS marks must be returned atomically.");
        }
        await using var close = Command(transaction, "UPDATE inventory_egais_return_cheque SET stock_posted = true WHERE receipt_id = $1;", id);
        await close.ExecuteNonQueryAsync(token);
    }
}
