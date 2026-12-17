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
        var returned = await ReadReturnedQuantitiesAsync(transaction, original, token);
        return SumRegisterReturnAmounts(RegisterReturnLineAmounts(sale, requested, returned, egais, marking));
    }

    private static async Task<Dictionary<Guid, long>> ReadReturnedQuantitiesAsync(NpgsqlTransaction transaction, Guid original,
        CancellationToken token)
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

        return returned;
    }

    private static (long Total, long Vat, long Discount, long Bonus) SumRegisterReturnAmounts(IEnumerable<RegisterReturnLineAmount> lines)
    {
        long total = 0, vat = 0, discount = 0, bonus = 0;
        foreach (var line in lines)
        {
            total += line.Total;
            vat += line.Vat;
            discount += line.Discount;
            bonus += line.Bonus;
        }
        return (total, vat, discount, bonus);
    }

    private sealed record RegisterReturnLineAmount(Guid Product, long Before, long Quantity, long Total, long Vat, long Discount, long Bonus);

    private static IEnumerable<RegisterReturnLineAmount> RegisterReturnLineAmounts(SubmitRegisterSaleRequest sale,
        SaleLineData[] requested, Dictionary<Guid, long> returned, RegisterEgaisReturnConfirmation? egais = null,
        IReadOnlyList<RegisterMarkingCode>? marking = null)
    {
        var quantities = sale.Lines.ToDictionary(line => Guid.Parse(line.ProductId), line => line.QuantityMilli);
        if (sale.Pricing is null || sale.Pricing.Lines.Count != quantities.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "Original receipt has no complete recorded prices. Reconcile manually.");
        }
        var pricing = sale.Pricing.Lines.ToDictionary(line => Guid.Parse(line.ProductId));
        // Ordinary sales store the spent bonus on the receipt, not its lines. Allocate in the same
        // original pricing order used by the register and the server's loyalty ledger.
        var bonusByProduct = new Dictionary<Guid, long>();
        long gross = sale.Pricing.Lines.Sum(cost => cost.TotalKopecks), previous = 0;
        foreach (var cost in sale.Pricing.Lines)
        {
            bonusByProduct.Add(Guid.Parse(cost.ProductId), sale.EgaisConfirmation is not null ? cost.BonusPaymentKopecks
                : AllocateBonus(sale.BonusCard?.PaymentKopecks ?? 0, previous, cost.TotalKopecks, gross));
            previous += cost.TotalKopecks;
        }
        var returnedMarks = egais?.Marks.Select(mark => mark.Code).ToHashSet(StringComparer.Ordinal);
        var originalMarks = sale.EgaisConfirmation?.Marks.ToLookup(mark => Guid.Parse(mark.ProductId), mark => mark.Code);
        var sourceCodes = sale.MarkingConfirmation?.Marks.ToLookup(mark => Guid.Parse(mark.Scan.ProductId), mark => mark.Scan.DataMatrix);
        var returnedCodes = marking?.Select(mark => mark.DataMatrix).ToHashSet(StringComparer.Ordinal);
        foreach (var line in requested)
        {
            var before = returned.GetValueOrDefault(line.Product);
            if (!quantities.TryGetValue(line.Product, out var units) || line.Quantity > units - before)
            {
                throw Failure(StatusCode.FailedPrecondition, "The quantity exceeds the remaining amount for the original receipt.");
            }

            if (!pricing.TryGetValue(line.Product, out var cost))
            {
                throw Failure(StatusCode.FailedPrecondition, "No original price for the returned product.");
            }
            if (returnedCodes is not null && sourceCodes?.Contains(line.Product) == true)
            {
                var marked = MarkedReturnedAmounts(cost.TotalKopecks, cost.VatKopecks, cost.DiscountKopecks,
                    sourceCodes[line.Product].ToArray(), returnedCodes);
                yield return new(line.Product, before, line.Quantity, marked.Total, marked.Vat, marked.Discount, 0);
                continue;
            }
            if (returnedMarks is not null && originalMarks?.Contains(line.Product) == true)
            {
                var marked = EgaisReturnedAmounts(cost.TotalKopecks, cost.VatKopecks, cost.DiscountKopecks,
                    originalMarks[line.Product], returnedMarks);
                yield return new(line.Product, before, line.Quantity, marked.Total, marked.Vat, marked.Discount, 0);
                continue;
            }
            var after = before + line.Quantity;
            var totalBefore = Portion(cost.TotalKopecks, before, units);
            var totalAfter = Portion(cost.TotalKopecks, after, units);
            yield return new(line.Product, before, line.Quantity, totalAfter - totalBefore,
                Portion(cost.VatKopecks, totalAfter, cost.TotalKopecks) - Portion(cost.VatKopecks, totalBefore, cost.TotalKopecks),
                Portion(cost.DiscountKopecks, after, units) - Portion(cost.DiscountKopecks, before, units),
                Portion(bonusByProduct[line.Product], totalAfter, cost.TotalKopecks) - Portion(bonusByProduct[line.Product], totalBefore, cost.TotalKopecks));
        }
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
