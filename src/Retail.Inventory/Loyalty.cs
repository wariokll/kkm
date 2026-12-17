using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Pricing;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeLoyaltyAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 15;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_bonus_program (
                id uuid PRIMARY KEY,
                revision bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
                accrual_basis_points integer NOT NULL CHECK (accrual_basis_points BETWEEN 0 AND 10000)
            );
            CREATE TABLE inventory_bonus_card (
                id uuid PRIMARY KEY,
                code text NOT NULL UNIQUE,
                customer_id uuid NOT NULL REFERENCES inventory_counterparty(id)
            );
            CREATE TABLE inventory_bonus_entry (
                document_id uuid PRIMARY KEY REFERENCES inventory_document(id),
                sale_id uuid NOT NULL REFERENCES inventory_document(id),
                customer_id uuid NOT NULL REFERENCES inventory_counterparty(id),
                delta_kopecks bigint NOT NULL
            );
            CREATE INDEX inventory_bonus_entry_sale ON inventory_bonus_entry (sale_id);
            CREATE INDEX inventory_bonus_entry_customer ON inventory_bonus_entry (customer_id);
            INSERT INTO inventory_schema VALUES (15);
            """);
        await migration.ExecuteNonQueryAsync();
        await using var defaults = Command(transaction, """
            INSERT INTO inventory_bonus_program (id, accrual_basis_points) VALUES ($1, 0);
            """, Guid.CreateVersion7());
        await defaults.ExecuteNonQueryAsync();
    }

    public Task<AddReferenceReply> SetBonusProgramAsync(Guid actor, Guid id, int rate, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await using var save = Command(transaction, """
                INSERT INTO inventory_bonus_program(id, accrual_basis_points) VALUES ($1, $2)
                ON CONFLICT(id) DO NOTHING RETURNING id;
                """, id, rate);
            if (await save.ExecuteScalarAsync(token) is Guid)
            {
                await audit.AppendAsync(transaction, actor, "loyalty.program_set", id, token);
                return new AddReferenceReply { Id = id.ToString() };
            }

            await using var lookup = Command(transaction, "SELECT accrual_basis_points FROM inventory_bonus_program WHERE id = $1;", id);
            if (await lookup.ExecuteScalarAsync(token) is not int existing || existing != rate)
            {
                throw Failure(StatusCode.AlreadyExists, "The bonus program ID has different content.");
            }
            return new AddReferenceReply { Id = id.ToString(), Duplicate = true };
        }, token);

    public Task<AddReferenceReply> EnrollBonusCardAsync(Guid actor, Guid id, Guid customer, string code, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await CheckCounterpartyRoleAsync(transaction, customer, "sale", token);
            await using var save = Command(transaction, """
                INSERT INTO inventory_bonus_card(id, code, customer_id) VALUES ($1, $2, $3)
                ON CONFLICT DO NOTHING RETURNING id;
                """, id, code, customer);
            if (await save.ExecuteScalarAsync(token) is Guid)
            {
                await audit.AppendAsync(transaction, actor, "loyalty.card_enrolled", id, token);
                return new AddReferenceReply { Id = id.ToString() };
            }

            await using var lookup = Command(transaction, """
                SELECT 1 FROM inventory_bonus_card WHERE id = $1 AND code = $2 AND customer_id = $3;
                """, id, code, customer);
            if (await lookup.ExecuteScalarAsync(token) is null)
            {
                throw Failure(StatusCode.AlreadyExists, "The card ID or code is already assigned.");
            }
            return new AddReferenceReply { Id = id.ToString(), Duplicate = true };
        }, token);

    public async Task<BonusCard> GetBonusCardAsync(string code, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT c.id, c.code, p.id, p.name, b.id, b.accrual_basis_points, e.epoch,
                wallet.balance::bigint, GREATEST(0, wallet.balance - COALESCE(
                    (SELECT sum(amount_kopecks) FROM inventory_bonus_payment WHERE customer_id = p.id AND state = 'reserved'), 0))::bigint
            FROM inventory_bonus_card c JOIN inventory_counterparty p ON p.id = c.customer_id
            CROSS JOIN LATERAL (
                SELECT COALESCE(sum(delta_kopecks), 0) AS balance FROM inventory_bonus_entry WHERE customer_id = p.id
            ) wallet
            CROSS JOIN (SELECT id, accrual_basis_points FROM inventory_bonus_program ORDER BY revision DESC LIMIT 1) b
            CROSS JOIN inventory_stock_epoch e
            WHERE c.code = $1;
            """, connection);
        query.Parameters.Add(new NpgsqlParameter { Value = code });
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The bonus card was not found.");
        }

        return new BonusCard
        {
            Id = row.GetGuid(0).ToString(), Code = row.GetString(1), CustomerId = row.GetGuid(2).ToString(),
            CustomerName = row.GetString(3),
            Program = new BonusProgram { Id = row.GetGuid(4).ToString(), AccrualBasisPoints = row.GetInt32(5) },
            CacheEpoch = row.GetGuid(6).ToString(), BalanceKopecks = row.GetInt64(7), AvailableKopecks = row.GetInt64(8)
        };
    }

    private async Task EarnBonusAsync(NpgsqlTransaction transaction, Guid actor, Guid sale, Guid customer,
        RegisterSalePricing pricing, RegisterBonusCard card, CancellationToken token)
    {
        var rate = await ReadBonusProgramRateAsync(transaction, customer, card, token);
        var earned = RegisterLinePricing.BonusFor(pricing.Lines.Sum(line => line.TotalKopecks) - card.PaymentKopecks, rate);
        var action = card.PaymentKopecks > 0 ? "loyalty.bonus_payment_posted" : "loyalty.bonus_earned";
        await AddBonusEntryAsync(transaction, actor, sale, sale, customer, earned - card.PaymentKopecks,
            action, token, earned, card.PaymentKopecks);
    }

    private static async Task<int> ReadBonusProgramRateAsync(NpgsqlTransaction transaction, Guid customer,
        RegisterBonusCard card, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT p.accrual_basis_points FROM inventory_bonus_program p
            WHERE p.id = $1 AND EXISTS (SELECT 1 FROM inventory_bonus_card WHERE id = $2 AND customer_id = $3);
            """, RequiredId(card.ProgramId, "bonus_card.program_id"), RequiredId(card.CardId, "bonus_card.card_id"), customer);
        if (await lookup.ExecuteScalarAsync(token) is not int rate)
        {
            throw Failure(StatusCode.FailedPrecondition, "The bonus card or program does not match the receipt.");
        }

        return rate;
    }

    private async Task ReverseBonusAsync(NpgsqlTransaction transaction, Guid actor, Guid reversal, Guid original,
        CancellationToken token)
    {
        await using var lookup = Command(transaction, "SELECT sale_id FROM inventory_bonus_entry WHERE document_id = $1;", original);
        if (await lookup.ExecuteScalarAsync(token) is Guid sale)
        {
            await AdjustSaleBonusAsync(transaction, actor, reversal, sale, reverseSale: sale == original, token);
        }
    }

    private async Task AdjustSaleBonusAsync(NpgsqlTransaction transaction, Guid actor, Guid document, Guid sale,
        bool reverseSale, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT e.customer_id, e.earned_kopecks, e.paid_kopecks, d.request,
                (SELECT sum(delta_kopecks) FROM inventory_bonus_entry WHERE sale_id = $1)::bigint
            FROM inventory_bonus_entry e JOIN inventory_document d ON d.id = e.document_id
            WHERE e.document_id = $1 AND e.sale_id = $1;
            """, sale);
        Guid customer;
        long earned;
        long paid;
        long balance;
        byte[] source;
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return;
            }
            customer = row.GetGuid(0);
            earned = row.GetInt64(1);
            paid = row.GetInt64(2);
            source = row.GetFieldValue<byte[]>(3);
            balance = row.GetInt64(4);
        }

        var remaining = reverseSale ? 0 : await RemainingSaleBonusAsync(transaction, sale, source, earned, paid, token);
        await AddBonusEntryAsync(transaction, actor, document, sale, customer, remaining - balance, "loyalty.bonus_adjusted", token);
    }

    private static async Task<long> RemainingSaleBonusAsync(NpgsqlTransaction transaction, Guid sale, byte[] request,
        long earned, long paid, CancellationToken token)
    {
        var original = SubmitRegisterSaleRequest.Parser.ParseFrom(request);
        var quantities = original.Lines.ToDictionary(line => Guid.Parse(line.ProductId), line => line.QuantityMilli);
        await using var query = Command(transaction, """
            SELECT lot.product_id, sum(m.quantity_milli)::bigint
            FROM inventory_document AS returned
            JOIN inventory_movement m ON m.document_id = returned.id
            JOIN inventory_lot lot ON lot.id = m.lot_id
            WHERE returned.return_of = $1
                AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = returned.id)
            GROUP BY lot.product_id;
            """, sale);
        var returned = new Dictionary<Guid, long>();
        await using (var lines = await query.ExecuteReaderAsync(token))
        {
            while (await lines.ReadAsync(token))
            {
                returned.Add(lines.GetGuid(0), lines.GetInt64(1));
            }
        }

        var originalMarks = original.EgaisConfirmation?.Marks.ToLookup(mark => Guid.Parse(mark.ProductId), mark => mark.Code);
        var returnedMarks = new HashSet<string>(StringComparer.Ordinal);
        if (originalMarks is not null)
        {
            await using var marked = Command(transaction, "SELECT code FROM inventory_egais_mark_sale WHERE sale_id = $1 AND returned_by IS NOT NULL;", sale);
            await using var rows = await marked.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
            {
                returnedMarks.Add(rows.GetString(0));
            }
        }

        // The register can submit approved returns out of order. Restore the exact
        // paid bonus and remove accrual on the actual cash returned, not on a
        // hypothetical prefix of the returned quantities.
        var cashParts = new Dictionary<Guid, (long Quantity, long Total, long Bonus)>();
        if (original.EgaisConfirmation is null && original.MarkingConfirmation is null && original.CardPayment is null)
        {
            await using var evidence = Command(transaction, """
                SELECT part.product_id, sum(part.quantity_milli)::bigint, sum(part.total_kopecks)::bigint, sum(part.bonus_kopecks)::bigint
                FROM inventory_register_cash_return_part part
                JOIN inventory_document posted ON posted.id = part.receipt_id
                WHERE part.original_id = $1 AND part.posted
                    AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = posted.id)
                GROUP BY part.product_id;
                """, sale);
            await using var rows = await evidence.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
            {
                cashParts.Add(rows.GetGuid(0), (rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3)));
            }
        }

        var total = original.Pricing.Lines.Sum(line => line.TotalKopecks);
        long previous = 0;
        long refundedCash = 0;
        long restored = 0;
        foreach (var line in original.Pricing.Lines)
        {
            var product = Guid.Parse(line.ProductId);
            var lineBonus = original.EgaisConfirmation is not null ? line.BonusPaymentKopecks
                : RegisterLinePricing.AllocateBonus(paid, previous, line.TotalKopecks, total);
            previous += line.TotalKopecks;
            var count = returned.GetValueOrDefault(product);
            if (!cashParts.TryGetValue(product, out var exact))
            {
                var amount = originalMarks?.Contains(product) == true
                    ? RegisterLinePricing.EgaisReturnedAmounts(line.TotalKopecks, line.VatKopecks, line.DiscountKopecks, originalMarks[product], returnedMarks).Total
                    : RegisterLinePricing.Portion(line.TotalKopecks, count, quantities[product]);
                var restoredLine = RegisterLinePricing.Portion(lineBonus, amount, line.TotalKopecks);
                restored += restoredLine;
                refundedCash += amount - restoredLine;
                continue;
            }

            var exactCash = exact.Total - exact.Bonus;
            var remainingCash = line.TotalKopecks - lineBonus - exactCash;
            var remainingBonus = lineBonus - exact.Bonus;
            // Pre-migration receipts and stock-only documents lack exact line
            // allocations. Preserve the quantity-based estimate for those alone,
            // bounded by the residual cash/bonus, with exact closure at full return.
            var approximate = RegisterLinePricing.Portion(line.TotalKopecks, count - exact.Quantity, quantities[product]);
            var approximateBonus = RegisterLinePricing.Portion(lineBonus, approximate, line.TotalKopecks);
            refundedCash += exactCash + (count == quantities[product] ? remainingCash : Math.Min(remainingCash, approximate - approximateBonus));
            restored += exact.Bonus + (count == quantities[product] ? remainingBonus : Math.Min(remainingBonus, approximateBonus));
        }

        var cash = total - paid;
        var removed = cash == 0 ? 0 : (long)((Int128)earned * refundedCash / cash);
        return earned - removed - (paid - restored);
    }

    private async Task AddBonusEntryAsync(NpgsqlTransaction transaction, Guid actor, Guid document, Guid sale,
        Guid customer, long delta, string action, CancellationToken token, long earned = 0, long paid = 0)
    {
        await using var balance = Command(transaction, """
            SELECT COALESCE(sum(delta_kopecks), 0) + $2 BETWEEN -9223372036854775808 AND 9223372036854775807
            FROM inventory_bonus_entry WHERE customer_id = $1;
            """, customer, delta);
        if (await balance.ExecuteScalarAsync(token) is not true)
        {
            throw Failure(StatusCode.FailedPrecondition, "The bonus balance exceeds the supported range.");
        }

        await using var insert = Command(transaction, """
            INSERT INTO inventory_bonus_entry(document_id, sale_id, customer_id, delta_kopecks, earned_kopecks, paid_kopecks)
            VALUES ($1, $2, $3, $4, $5, $6);
            """, document, sale, customer, delta, earned, paid);
        await insert.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, actor, action, document, token);
    }
}
