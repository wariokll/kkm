using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeCashReturnPartsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 37;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        // A register can queue multiple approved partial returns before posting any of them.
        // Persist their allocated quantity intervals (including the rounding boundary) atomically.
        await using var migration = Command(transaction, """
            CREATE TABLE inventory_register_cash_return_part (
                receipt_id uuid NOT NULL REFERENCES inventory_register_return_approval(receipt_id),
                original_id uuid NOT NULL REFERENCES inventory_register_sale(receipt_id),
                product_id uuid NOT NULL REFERENCES inventory_product(id),
                before_milli bigint NOT NULL CHECK(before_milli >= 0),
                quantity_milli bigint NOT NULL CHECK(quantity_milli > 0),
                total_kopecks bigint NOT NULL CHECK(total_kopecks >= 0),
                vat_kopecks bigint NOT NULL CHECK(vat_kopecks BETWEEN 0 AND total_kopecks),
                discount_kopecks bigint NOT NULL CHECK(discount_kopecks >= 0),
                bonus_kopecks bigint NOT NULL CHECK(bonus_kopecks BETWEEN 0 AND total_kopecks),
                posted boolean NOT NULL DEFAULT false,
                PRIMARY KEY(receipt_id, product_id)
            );
            CREATE INDEX inventory_register_cash_return_source ON inventory_register_cash_return_part(original_id) WHERE NOT posted;
            CREATE INDEX inventory_register_cash_return_history ON inventory_register_cash_return_part(original_id) WHERE posted;
            ALTER TABLE inventory_register_return ADD COLUMN cash_parts_recorded boolean NOT NULL DEFAULT false;
            INSERT INTO inventory_schema VALUES (37);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static async Task RequireNoPendingCashReturnAsync(NpgsqlTransaction transaction, Guid original, CancellationToken token)
    {
        await using var find = Command(transaction,
            "SELECT 1 FROM inventory_register_cash_return_part WHERE original_id = $1 AND NOT posted LIMIT 1;", original);
        if (await find.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "Post the approved register cash return before changing the source document.");
        }
    }

    private static async Task CheckRegisterCashReturnAsync(NpgsqlTransaction transaction, Guid id, Guid original,
        SubmitRegisterReturnRequest receipt, SaleLineData[] lines, CancellationToken token)
    {
        if (receipt.CardRefund is not null || receipt.EgaisConfirmation is not null || receipt.MarkingCodes.Count != 0)
        {
            return; // the corresponding tender/mark-specific checks verify those amounts
        }

        await using var read = Command(transaction, "SELECT request FROM inventory_document WHERE id = $1;", original);
        if (await read.ExecuteScalarAsync(token) is not byte[] data)
        {
            throw Failure(StatusCode.NotFound, "The original register receipt has not been posted.");
        }
        var sale = SubmitRegisterSaleRequest.Parser.ParseFrom(data);
        if (sale.EgaisConfirmation is not null)
        {
            return; // ordinary items from a mixed EGAIS receipt also use its own allocation rules
        }

        await CheckReturnSourceAsync(transaction, original, "customer_return", token);
        var occupied = await ReadReturnedQuantitiesAsync(transaction, original, token);
        var reserved = new Dictionary<Guid, RegisterReturnLineAmount>();
        await using var pending = Command(transaction, """
            SELECT receipt_id, product_id, before_milli, quantity_milli, total_kopecks, vat_kopecks, discount_kopecks, bonus_kopecks
            FROM inventory_register_cash_return_part WHERE original_id = $1 AND NOT posted;
            """, original);
        await using (var rows = await pending.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                var product = rows.GetGuid(1);
                occupied[product] = checked(occupied.GetValueOrDefault(product) + rows.GetInt64(3));
                if (rows.GetGuid(0) == id)
                {
                    reserved.Add(product, new(product, rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5),
                        rows.GetInt64(6), rows.GetInt64(7)));
                }
            }
        }

        if (reserved.Count == 0)
        {
            await CheckCashReturnHistoryAsync(transaction, original, sale, occupied, token);
        }

        var before = reserved.Count == 0 ? occupied : reserved.ToDictionary(item => item.Key, item => item.Value.Before);
        var parts = RegisterReturnLineAmounts(sale, lines, before).ToArray();
        if ((receipt.TotalKopecks, receipt.VatKopecks, receipt.DiscountKopecks, receipt.BonusPaymentKopecks) != SumRegisterReturnAmounts(parts))
        {
            throw Failure(StatusCode.FailedPrecondition, "Return amounts must match the original cash receipt and remaining quantities.");
        }
        if (reserved.Count != 0)
        {
            if (reserved.Count != parts.Length || parts.Any(part => reserved.GetValueOrDefault(part.Product) != part))
            {
                throw Failure(StatusCode.FailedPrecondition, "The return line amounts do not match the recorded approval.");
            }
            return;
        }

        await using var save = Command(transaction, """
            INSERT INTO inventory_register_cash_return_part(receipt_id, original_id, product_id, before_milli, quantity_milli,
                total_kopecks, vat_kopecks, discount_kopecks, bonus_kopecks)
            SELECT $1, $2, product, prior, quantity, total, vat, discount, bonus
            FROM unnest($3::uuid[], $4::bigint[], $5::bigint[], $6::bigint[], $7::bigint[], $8::bigint[], $9::bigint[])
                AS r(product, prior, quantity, total, vat, discount, bonus);
            """, id, original, parts.Select(l => l.Product).ToArray(), parts.Select(l => l.Before).ToArray(),
            parts.Select(l => l.Quantity).ToArray(), parts.Select(l => l.Total).ToArray(), parts.Select(l => l.Vat).ToArray(),
            parts.Select(l => l.Discount).ToArray(), parts.Select(l => l.Bonus).ToArray());
        await save.ExecuteNonQueryAsync(token);
    }

    private static async Task CheckCashReturnHistoryAsync(NpgsqlTransaction transaction, Guid original, SubmitRegisterSaleRequest sale,
        Dictionary<Guid, long> occupied, CancellationToken token)
    {
        if (occupied.Count == 0)
        {
            return;
        }

        // Stock-only returns have no verified cash amounts. Historical over/underpayments or a reversal
        // out of rounding order can leave a residual: do not infer a payout from quantity alone.
        await using var history = Command(transaction, """
            SELECT doc.id, CASE WHEN cash.receipt_id IS NOT NULL THEN doc.request END, coalesce(cash.cash_parts_recorded, false)
            FROM inventory_document doc LEFT JOIN inventory_register_return cash ON cash.receipt_id = doc.id
            WHERE doc.return_of = $1 AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = doc.id)
            UNION ALL
            SELECT approval.receipt_id, approval.request, true FROM inventory_register_return_approval approval
            WHERE approval.receipt_id IN (SELECT receipt_id FROM inventory_register_cash_return_part WHERE original_id = $1 AND NOT posted);
            """, original);
        decimal total = 0, vat = 0, discount = 0, bonus = 0;
        var active = new List<Guid>();
        var lineHistory = new CashReturnHistory();
        await using (var rows = await history.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                if (rows.IsDBNull(1))
                {
                    throw Failure(StatusCode.FailedPrecondition, "An earlier stock-only return has no verified cash amounts. Reconcile manually.");
                }
                var part = SubmitRegisterReturnRequest.Parser.ParseFrom(rows.GetFieldValue<byte[]>(1));
                if (!part.HasTotalKopecks || !part.HasVatKopecks)
                {
                    throw Failure(StatusCode.FailedPrecondition, "An earlier return has no verified cash amounts. Reconcile manually.");
                }
                if (rows.GetBoolean(2))
                {
                    active.Add(rows.GetGuid(0));
                }
                else
                {
                    lineHistory.AddLegacy(part);
                }
                total += part.TotalKopecks;
                vat += part.VatKopecks;
                discount += part.DiscountKopecks;
                bonus += part.BonusPaymentKopecks;
            }
        }
        var expected = RegisterReturnLineAmounts(sale, occupied.Select(pair => new SaleLineData(pair.Key, pair.Value)).ToArray(), [])
            .ToDictionary(line => line.Product);
        var header = SumRegisterReturnAmounts(expected.Values);
        if (total != header.Total || vat != header.Vat || discount != header.Discount || bonus != header.Bonus)
        {
            throw Failure(StatusCode.FailedPrecondition, "Prior cash returns do not reconcile to the original prices. Reconcile manually.");
        }
        // A reversal can create a non-contiguous set of rounded portions. Even when two
        // discrepancies cancel at receipt level, do not roll money between products.
        await using var exact = Command(transaction, """
            SELECT product_id, sum(quantity_milli)::bigint, sum(total_kopecks)::bigint, sum(vat_kopecks)::bigint,
                sum(discount_kopecks)::bigint, sum(bonus_kopecks)::bigint
            FROM inventory_register_cash_return_part WHERE receipt_id = ANY($1) GROUP BY product_id;
            """, active.ToArray());
        await using var parts = await exact.ExecuteReaderAsync(token);
        while (await parts.ReadAsync(token))
        {
            lineHistory.Add(parts.GetGuid(0), new(parts.GetInt64(1), parts.GetInt64(2), parts.GetInt64(3), parts.GetInt64(4), parts.GetInt64(5)));
        }
        lineHistory.Verify(expected.ToDictionary(pair => pair.Key,
            pair => new CashReturnHistory.Amounts(pair.Value.Quantity, pair.Value.Total, pair.Value.Vat, pair.Value.Discount, pair.Value.Bonus)));
    }
}

internal sealed class CashReturnHistory
{
    internal readonly record struct Amounts(decimal Quantity, decimal Total, decimal Vat, decimal Discount, decimal Bonus);

    private readonly Dictionary<Guid, Amounts> _byProduct = [];

    internal void AddLegacy(SubmitRegisterReturnRequest receipt)
    {
        if (receipt.Lines.Count != 1)
        {
            throw Reconcile("A prior cash return has no verified amounts by product.");
        }

        // A single product owns the complete captured receipt amounts. Never
        // spread a legacy multi-product total by price or quantity.
        var line = receipt.Lines[0];
        if (!Guid.TryParseExact(line.ProductId, "D", out var product) || line.QuantityMilli <= 0
            || !receipt.HasTotalKopecks || !receipt.HasVatKopecks || receipt.TotalKopecks < 0
            || receipt.VatKopecks < 0 || receipt.VatKopecks > receipt.TotalKopecks || receipt.DiscountKopecks < 0
            || receipt.BonusPaymentKopecks < 0 || receipt.BonusPaymentKopecks > receipt.TotalKopecks)
        {
            throw Reconcile("A prior single-product cash return has no verifiable line.");
        }
        Add(product, new(line.QuantityMilli, receipt.TotalKopecks, receipt.VatKopecks, receipt.DiscountKopecks, receipt.BonusPaymentKopecks));
    }

    internal void Add(Guid product, Amounts part)
    {
        var before = _byProduct.GetValueOrDefault(product);
        _byProduct[product] = new(before.Quantity + part.Quantity, before.Total + part.Total, before.Vat + part.Vat,
            before.Discount + part.Discount, before.Bonus + part.Bonus);
    }

    internal void Verify(IReadOnlyDictionary<Guid, Amounts> expected)
    {
        if (_byProduct.Count != expected.Count || _byProduct.Any(pair => !expected.TryGetValue(pair.Key, out var amount) || pair.Value != amount))
        {
            throw Reconcile("Prior cash return lines do not reconcile to the original prices.");
        }
    }

    private static RpcException Reconcile(string message) => new(new Status(StatusCode.FailedPrecondition, message + " Reconcile manually."));
}
