using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Pricing.RegisterLinePricing;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeCardRefundsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 18;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var schema = Command(transaction, """
            ALTER TABLE inventory_register_card_payment
                DROP CONSTRAINT inventory_register_card_payment_amount_kopecks_check,
                ADD COLUMN original_receipt_id uuid REFERENCES inventory_register_card_payment(receipt_id),
                ADD CHECK (amount_kopecks >= 0 AND (original_receipt_id IS NOT NULL OR amount_kopecks > 0));
            INSERT INTO inventory_schema VALUES (18);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    private static async Task RequireNonCardDocumentAsync(NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        await using var query = Command(transaction, "SELECT 1 FROM inventory_register_card_payment WHERE receipt_id = $1;", id);
        if (await query.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "A card payment must be reconciled via the original register and terminal.");
        }
    }

    private static async Task CheckRegisterCardRefundAsync(NpgsqlTransaction transaction, Guid id, Guid original,
        SaleLineData[] requested, SubmitRegisterReturnRequest receipt, CancellationToken token)
    {
        await using var find = Command(transaction, """
            SELECT card.operation_id, sale.request FROM inventory_register_card_payment AS card
            JOIN inventory_document AS sale ON sale.id = card.receipt_id WHERE card.receipt_id = $1;
            """, original);
        SubmitRegisterSaleRequest sale;
        await using (var row = await find.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                if (receipt.CardRefund is not null)
                {
                    throw Failure(StatusCode.FailedPrecondition, "The original receipt has no card payment.");
                }
                return;
            }

            if (receipt.CardRefund is not { } refund || refund.OperationId != id.ToString()
                || refund.OriginalOperationId != row.GetGuid(0).ToString() || receipt.BonusPaymentKopecks != 0
                || refund.AmountKopecks != receipt.TotalKopecks)
            {
                throw Failure(StatusCode.FailedPrecondition, "The card refund must match the original terminal operation and receipt amount.");
            }
            sale = SubmitRegisterSaleRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(1));
        }

        var amount = await ReadRegisterReturnAmountsAsync(transaction, original, sale, requested, receipt.EgaisConfirmation, token);
        if (receipt.TotalKopecks != amount.Total || receipt.VatKopecks != amount.Vat || receipt.DiscountKopecks != amount.Discount)
        {
            throw Failure(StatusCode.FailedPrecondition, "The card refund amounts do not match the original prices and returned quantities.");
        }
    }

    private static async Task<(long Total, long Vat, long Discount, long Bonus)> ReadRegisterReturnAmountsAsync(
        NpgsqlTransaction transaction, Guid original, SubmitRegisterSaleRequest sale, SaleLineData[] requested,
        RegisterEgaisReturnConfirmation? egais, CancellationToken token, IReadOnlyList<RegisterMarkingCode>? marking = null)
    {
        await using var already = Command(transaction, """
            SELECT lot.product_id, sum(move.quantity_milli)::bigint FROM inventory_document AS doc
            JOIN inventory_movement AS move ON move.document_id = doc.id
            JOIN inventory_lot AS lot ON lot.id = move.lot_id
            WHERE doc.return_of = $1 AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = doc.id)
            GROUP BY lot.product_id;
            """, original);
        var returned = new Dictionary<Guid, long>();
        await using (var rows = await already.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                returned.Add(rows.GetGuid(0), rows.GetInt64(1));
            }
        }

        var quantities = sale.Lines.ToDictionary(line => Guid.Parse(line.ProductId), line => line.QuantityMilli);
        var pricing = sale.Pricing.Lines.ToDictionary(line => Guid.Parse(line.ProductId));
        var returnedMarks = egais?.Marks.Select(mark => mark.Code).ToHashSet(StringComparer.Ordinal);
        var originalMarks = sale.EgaisConfirmation?.Marks.ToLookup(mark => Guid.Parse(mark.ProductId), mark => mark.Code);
        var sourceCodes = sale.MarkingConfirmation?.Marks.ToLookup(mark => Guid.Parse(mark.Scan.ProductId), mark => mark.Scan.DataMatrix);
        var returnedCodes = marking?.Select(mark => mark.DataMatrix).ToHashSet(StringComparer.Ordinal);
        long total = 0;
        long vat = 0;
        long discount = 0;
        long bonus = 0;
        foreach (var line in requested)
        {
            var before = returned.GetValueOrDefault(line.Product);
            if (!quantities.TryGetValue(line.Product, out var units) || line.Quantity > units - before)
            {
                throw Failure(StatusCode.FailedPrecondition, "The quantity exceeds the remaining amount for the original receipt.");
            }

            var cost = pricing[line.Product];
            if (returnedCodes is not null && sourceCodes?.Contains(line.Product) == true)
            {
                var marked = MarkedReturnedAmounts(cost.TotalKopecks, cost.VatKopecks, cost.DiscountKopecks,
                    sourceCodes[line.Product].ToArray(), returnedCodes);
                total += marked.Total;
                vat += marked.Vat;
                discount += marked.Discount;
                continue;
            }
            if (returnedMarks is not null && originalMarks?.Contains(line.Product) == true)
            {
                var marked = EgaisReturnedAmounts(cost.TotalKopecks, cost.VatKopecks, cost.DiscountKopecks,
                    originalMarks[line.Product], returnedMarks);
                total += marked.Total;
                vat += marked.Vat;
                discount += marked.Discount;
                continue;
            }
            var after = before + line.Quantity;
            var totalBefore = Portion(cost.TotalKopecks, before, units);
            var totalAfter = Portion(cost.TotalKopecks, after, units);
            total += totalAfter - totalBefore;
            vat += Portion(cost.VatKopecks, totalAfter, cost.TotalKopecks) - Portion(cost.VatKopecks, totalBefore, cost.TotalKopecks);
            discount += Portion(cost.DiscountKopecks, after, units) - Portion(cost.DiscountKopecks, before, units);
            bonus += Portion(cost.BonusPaymentKopecks, totalAfter, cost.TotalKopecks) - Portion(cost.BonusPaymentKopecks, totalBefore, cost.TotalKopecks);
        }
        return (total, vat, discount, bonus);
    }

    private static async Task WriteRegisterCardRefundAsync(NpgsqlTransaction transaction, Guid id, Guid operation, Guid original, long amount,
        CancellationToken token)
    {
        await using var write = Command(transaction, """
            INSERT INTO inventory_register_card_payment(receipt_id, operation_id, amount_kopecks, original_receipt_id)
            VALUES ($1, $2, $3, $4) ON CONFLICT(operation_id) DO NOTHING;
            """, id, operation, amount, original);
        if (await write.ExecuteNonQueryAsync(token) != 1)
        {
            throw Failure(StatusCode.AlreadyExists, "This terminal operation is already linked to a different receipt.");
        }
    }
}
