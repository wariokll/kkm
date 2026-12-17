using System.Data;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Pricing.RegisterLinePricing;

namespace Retail.BackOffice;

internal sealed record Sheet(string Name, string[] Header)
{
    internal List<object?[]> Rows { get; } = [];
    internal void Add(params object?[] values)
    {
        if (values.Length != Header.Length) throw new InvalidDataException($"Число столбцов: {Name}");
        Rows.Add(values);
    }
}

internal static class Reports
{
    internal static async Task<int> WriteAsync(DateOnly from, DateOnly through, string output, CancellationToken token)
    {
        var documents = new Sheet("Документы", ["Документ", "Дата UTC", "Операция", "Контрагент", "ИНН", "Возврат к", "Сторно к"]);
        var edo = new Sheet("УПД ГИС МТ", ["Документ", "Дата UTC", "Контрагент", "ИНН", "Внешний ID"]);
        var turnover = new Sheet("Обороты", ["Склад", "ID склада", "Товар", "ID товара", "Артикул", "Ед.",
            "На начало", "Приход", "Расход", "На конец", "Продано нетто", "Оборотов"]);
        var expiry = new Sheet("Остатки партий", ["Склад", "ID склада", "Товар", "ID товара", "Ед.", "Партия", "Остаток", "Сумма, ₽",
            "Годен до", "Дней на конец периода", "ЕГАИС форма 2", "Производственная партия"]);
        var losses = new Sheet("Списания", ["Документ", "Дата UTC", "Сторно к", "Склад", "ID склада", "Товар", "ID товара", "Ед.", "Количество", "Сумма, ₽"]);
        var checks = new Sheet("Кассовые операции", ["Документ", "Дата UTC", "Вид", "Сторно к", "Касса", "Кассир",
            "Сумма, ₽", "Карта, ₽", "Бонусы, ₽", "Наличные, ₽", "НДС, ₽"]);
        var profit = new Sheet("Прибыль", ["Точка", "ID точки", "Склад", "ID склада", "Кассир", "Товар", "ID товара", "Ед.", "Продано нетто",
            "Сумма после бонусов, ₽", "Себестоимость, ₽", "Разница, ₽", "Строк без цены"]);
        var byStore = new Sheet("По точкам", ["Точка", "ID точки", "Сумма после бонусов, ₽", "Себестоимость, ₽",
            "Разница, ₽", "Строк без цены"]);
        var byProduct = new Sheet("По товарам", ["Товар", "ID товара", "Ед.", "Продано нетто", "Сумма после бонусов, ₽",
            "Себестоимость, ₽", "Разница, ₽", "Строк без цены"]);
        var byCashier = new Sheet("По кассирам", ["Кассир", "Сумма после бонусов, ₽", "Себестоимость, ₽", "Разница, ₽", "Строк без цены"]);
        var gaps = new Sheet("Сверка", ["Документ", "Проблема"]);
        var parameters = new Sheet("Период", ["С (UTC)", "По включительно (UTC)", "Примечание"]);
        parameters.Add(from, through, "Управленческие данные. Пробелы в суммах см. на листе «Сверка».");

        await using var db = new NpgsqlConnection(Program.Setting("RetailReports__Connection"));
        await db.OpenAsync(token);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx))
            await readOnly.ExecuteNonQueryAsync(token);

        async Task Query(string sql, Action<NpgsqlDataReader> visit)
        {
            await using var cmd = new NpgsqlCommand(sql, db, tx);
            cmd.Parameters.Add(new NpgsqlParameter { Value = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) });
            cmd.Parameters.Add(new NpgsqlParameter { Value = through.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) });
            await using var rows = await cmd.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) visit(rows);
        }

        await Query("""
            SELECT d.id,d.posted_at,d.kind,c.name,c.tax_id,d.return_of,d.reverses,upd.external_id
            FROM inventory_document d
            LEFT JOIN inventory_counterparty c ON c.id=d.counterparty_id
            LEFT JOIN inventory_marking_receipt upd ON upd.document_id=d.id
            WHERE d.posted_at >= $1 AND d.posted_at < $2 ORDER BY d.posted_at,d.id
            """, r =>
        {
            documents.Add(r[0],r[1],r[2],r[3],r[4],r[5],r[6]);
            if (!r.IsDBNull(7)) edo.Add(r[0],r[1],r[3],r[4],r[7]);
        });

        await Query("""
            SELECT w.name,w.id,p.name,p.id,p.source_id,u.symbol,
              coalesce(sum(m.quantity_milli) FILTER (WHERE d.posted_at < $1),0)/1000,
              coalesce(sum(m.quantity_milli) FILTER (WHERE d.posted_at >= $1 AND m.quantity_milli > 0),0)/1000,
              -coalesce(sum(m.quantity_milli) FILTER (WHERE d.posted_at >= $1 AND m.quantity_milli < 0),0)/1000,
              sum(m.quantity_milli)/1000,
              -coalesce(sum(m.quantity_milli) FILTER (WHERE d.posted_at >= $1 AND
                coalesce(orig.kind,d.kind) IN ('sale','customer_return')),0)/1000
            FROM inventory_movement m JOIN inventory_document d ON d.id=m.document_id
            LEFT JOIN inventory_document orig ON orig.id=d.reverses
            JOIN inventory_lot l ON l.id=m.lot_id JOIN inventory_warehouse w ON w.id=l.warehouse_id
            JOIN inventory_product p ON p.id=l.product_id LEFT JOIN inventory_measurement_unit u ON u.id=p.unit_id
            WHERE d.posted_at < $2 GROUP BY w.id,p.id,u.symbol ORDER BY w.id,p.id
            """, r =>
        {
            var average = (r.GetDecimal(6) + r.GetDecimal(9))/2;
            turnover.Add(r[0],r[1],r[2],r[3],r[4],r[5],r[6],r[7],r[8],r[9],r[10],
                average > 0 ? decimal.Round(r.GetDecimal(10)/average, 6) : null);
        });

        await Query("""
            SELECT w.name,w.id,p.name,p.id,u.symbol,l.id,sum(m.quantity_milli)/1000,
                sum(m.quantity_milli)*l.unit_cost_kopecks/100000,l.expiration_date,
                l.egais_form2_id,ml.production_batch_number
            FROM inventory_movement m JOIN inventory_document d ON d.id=m.document_id
            JOIN inventory_lot l ON l.id=m.lot_id JOIN inventory_warehouse w ON w.id=l.warehouse_id
            JOIN inventory_product p ON p.id=l.product_id LEFT JOIN inventory_measurement_unit u ON u.id=p.unit_id
            LEFT JOIN inventory_marking_receipt_lot ml ON ml.lot_id=l.id
            WHERE $1::timestamptz < $2 AND d.posted_at < $2
            GROUP BY w.id,p.id,u.symbol,l.id,ml.production_batch_number HAVING sum(m.quantity_milli) <> 0
            ORDER BY l.expiration_date,l.id
            """, r => expiry.Add(r[0],r[1],r[2],r[3],r[4],r[5],r[6],r[7],
                r.IsDBNull(8) ? null : r.GetFieldValue<DateOnly>(8),
                r.IsDBNull(8) ? null : r.GetFieldValue<DateOnly>(8).DayNumber - through.DayNumber,r[9],r[10]));

        bool cashEvidence;
        await using (var capability = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM inventory_schema WHERE version = 37);", db, tx))
            cashEvidence = await capability.ExecuteScalarAsync(token) is true;
        // Fixed SQL fragments for 37+ and historical backups. The marker on the receipt
        // distinguishes genuine historical fallback from missing evidence of a recent return.
        var cashColumns = cashEvidence
            ? "coalesce(rr.cash_parts_recorded,false), cash.quantity_milli,cash.total_kopecks,cash.vat_kopecks,cash.discount_kopecks,cash.bonus_kopecks"
            : "false,NULL::bigint,NULL::bigint,NULL::bigint,NULL::bigint,NULL::bigint";
        var cashJoin = cashEvidence
            ? "LEFT JOIN inventory_register_cash_return_part cash ON cash.receipt_id=rr.receipt_id AND cash.product_id=p.id AND cash.posted"
            : "";
        var historicalRefund = cashEvidence ? "rr.receipt_id IS NOT NULL AND NOT rr.cash_parts_recorded" : "rr.receipt_id IS NOT NULL";

        var lines = new List<ProfitLine>();
        var receiptNet = new Dictionary<Guid, decimal?>();
        var cashReceipts = new Dictionary<Guid, CashReportAmounts>();
        await Query($"""
            WITH flow AS (
              SELECT d.id,w.id AS wh,p.id AS product,-sum(m.quantity_milli)/1000 AS qty,
                  -sum(m.quantity_milli::numeric*l.unit_cost_kopecks)/100000 AS cost
              FROM inventory_movement m JOIN inventory_document d ON d.id=m.document_id
              JOIN inventory_lot l ON l.id=m.lot_id JOIN inventory_warehouse w ON w.id=l.warehouse_id
              JOIN inventory_product p ON p.id=l.product_id
              WHERE d.posted_at >= $1 AND d.posted_at < $2 GROUP BY d.id,w.id,p.id
            )
            SELECT d.id,d.posted_at,d.reverses,b.kind,w.name,w.id,p.name,p.id,u.symbol,f.qty,f.cost,
                s.name,s.id,coalesce(rs.register_id,rr.register_id),coalesce(rs.cashier_id,rr.cashier_id),
                CASE WHEN rs.receipt_id IS NOT NULL OR rr.receipt_id IS NOT NULL THEN b.request END,
                original.request,
                CASE WHEN {historicalRefund} THEN (
                  SELECT coalesce(sum(m.quantity_milli),0)::bigint FROM inventory_document prev
                  JOIN inventory_movement m ON m.document_id=prev.id
                  JOIN inventory_lot l ON l.id=m.lot_id AND l.product_id=p.id
                  WHERE prev.return_of=b.return_of AND prev.posted_at < b.posted_at
                  AND NOT EXISTS (SELECT 1 FROM inventory_document rev WHERE rev.reverses=prev.id AND rev.posted_at < b.posted_at)
                ) END,
                {cashColumns}
            FROM flow f JOIN inventory_document d ON d.id=f.id JOIN inventory_document b ON b.id=coalesce(d.reverses,d.id)
            JOIN inventory_warehouse w ON w.id=f.wh LEFT JOIN inventory_store s ON s.id=w.store_id
            JOIN inventory_product p ON p.id=f.product LEFT JOIN inventory_measurement_unit u ON u.id=p.unit_id
            LEFT JOIN inventory_register_sale rs ON rs.receipt_id=b.id
            LEFT JOIN inventory_register_return rr ON rr.receipt_id=b.id
            LEFT JOIN inventory_document original ON original.id=rr.original_receipt_id
            {cashJoin}
            WHERE b.kind IN ('sale','customer_return','write_off') ORDER BY d.posted_at,d.id,p.id
            """, r =>
        {
            if (r.GetString(3) == "write_off")
            {
                losses.Add(r[0],r[1],r[2],r[4],r[5],r[6],r[7],r[8],r[9],r[10]);
                return;
            }
            var key = new ProfitKey(r[11],r[12],r[4],r[5],r[14],r[6],r[7],r[8]);
            decimal? revenue = null;
            CashReportAmounts? evidence = null;
            var id = r.GetGuid(0);
            if (!r.IsDBNull(15))
            {
                var returned = r.GetString(3) == "customer_return";
                var sign = (returned ? -1 : 1) * (r.IsDBNull(2) ? 1 : -1);
                var sale = SubmitRegisterSaleRequest.Parser.ParseFrom(r.GetFieldValue<byte[]>(returned ? 16 : 15));
                var refund = returned ? SubmitRegisterReturnRequest.Parser.ParseFrom(r.GetFieldValue<byte[]>(15)) : null;
                if (!receiptNet.ContainsKey(id))
                {
                    decimal? gross = refund != null ? refund.HasTotalKopecks ? refund.TotalKopecks : null :
                        sale.Pricing?.Lines.Sum(l => (decimal)l.TotalKopecks);
                    decimal? vat = refund != null ? refund.HasVatKopecks ? refund.VatKopecks : null :
                        sale.Pricing?.Lines.Sum(l => (decimal)l.VatKopecks);
                    var card = returned ? refund!.CardRefund?.AmountKopecks ?? 0 : sale.CardPayment?.AmountKopecks ?? 0;
                    var bonus = returned ? refund!.BonusPaymentKopecks : sale.BonusCard?.PaymentKopecks ?? 0;
                    var net = (gross - bonus) / 100m;
                    receiptNet.Add(id, gross >= (decimal)card + bonus ? sign * net : null);
                    checks.Add(id,r[1],r[3],r[2],r[13],r[14],sign*gross/100m,sign*card/100m,sign*bonus/100m,
                        sign*(gross-card-bonus)/100m,sign*vat/100m);
                    if (gross == null) gaps.Add(id,"В кассовом документе нет итоговой суммы.");
                    else if (net is null || gross < (decimal)card + bonus)
                        gaps.Add(id,"Оплата по частям не совпадает с итогом кассового документа.");
                }
                if (r.GetBoolean(18))
                {
                    cashReceipts.TryAdd(id, new(refund!.TotalKopecks, refund.VatKopecks, refund.DiscountKopecks, refund.BonusPaymentKopecks));
                    if (!r.IsDBNull(19) && r.GetInt64(19) == Math.Abs(r.GetDecimal(9))*1000)
                    {
                        evidence = new(r.GetInt64(20), r.GetInt64(21), r.GetInt64(22), r.GetInt64(23));
                        revenue = sign * (evidence.Total - evidence.Bonus)/100m;
                    }
                }
                else
                {
                    revenue = sign * NetLine(sale, refund, r.GetGuid(7), returned ? r.GetInt64(17) : 0)/100m;
                }
            }
            if (revenue is null) gaps.Add(id,$"Нет суммы для товара {r[7]}; прибыль по группе не рассчитана.");
            lines.Add(new(id, key, r.GetDecimal(9), r.GetDecimal(10), revenue, evidence));
        });
        await tx.CommitAsync(token);
        var invalid = new HashSet<Guid>();
        foreach (var group in lines.Where(line => receiptNet.ContainsKey(line.Document)).GroupBy(line => line.Document))
        {
            var expected = receiptNet[group.Key];
            var hasAllRevenue = group.All(line => line.Revenue.HasValue);
            if (cashReceipts.TryGetValue(group.Key, out var cash) && (group.Any(line => line.Cash is null)
                || !cash.Equals(new CashReportAmounts(group.Sum(line => line.Cash!.Total), group.Sum(line => line.Cash!.Vat),
                    group.Sum(line => line.Cash!.Discount), group.Sum(line => line.Cash!.Bonus)))))
            {
                invalid.Add(group.Key);
                gaps.Add(group.Key, "Строки сохранённого наличного возврата не совпали с кассовым документом; прибыль не рассчитана.");
                continue;
            }
            if (expected is not null && hasAllRevenue && group.Sum(line => line.Revenue) == expected)
                continue;
            invalid.Add(group.Key);
            if (expected is not null && hasAllRevenue)
                gaps.Add(group.Key, "Сумма товарных строк после бонусов не совпала с итогом чека; прибыль не рассчитана.");
        }
        var approved = lines.Select(line => invalid.Contains(line.Document) ? line with { Revenue = null } : line).ToArray();
        foreach (var group in approved.GroupBy(line => line.Key))
        {
            var k = group.Key;
            var (quantity,revenue,cost,missing) = Aggregate(group);
            profit.Add(k.Store,k.StoreId,k.Warehouse,k.WarehouseId,k.Cashier,k.Product,k.ProductId,k.Unit,
                quantity,revenue,cost,revenue-cost,missing);
        }
        foreach (var group in approved.GroupBy(line => (line.Key.Store,line.Key.StoreId)))
        {
            var (_,revenue,cost,missing) = Aggregate(group);
            byStore.Add(group.Key.Store,group.Key.StoreId,revenue,cost,revenue-cost,missing);
        }
        foreach (var group in approved.GroupBy(line => (line.Key.Product,line.Key.ProductId,line.Key.Unit)))
        {
            var (quantity,revenue,cost,missing) = Aggregate(group);
            byProduct.Add(group.Key.Product,group.Key.ProductId,group.Key.Unit,quantity,revenue,cost,revenue-cost,missing);
        }
        foreach (var group in approved.GroupBy(line => line.Key.Cashier))
        {
            var (_,revenue,cost,missing) = Aggregate(group);
            byCashier.Add(group.Key,revenue,cost,revenue-cost,missing);
        }
        Export.Write(output, [parameters,profit,byStore,byProduct,byCashier,checks,turnover,expiry,losses,documents,edo,gaps]);
        Console.WriteLine($"Документов: {documents.Rows.Count}. Требуют сверки: {gaps.Rows.Count} строк.");
        return gaps.Rows.Count == 0 ? 0 : 3;
    }

    private record ProfitKey(object Store, object StoreId, object Warehouse, object WarehouseId, object Cashier,
        object Product, object ProductId, object Unit);
    private sealed record CashReportAmounts(decimal Total, decimal Vat, decimal Discount, decimal Bonus);
    private record ProfitLine(Guid Document, ProfitKey Key, decimal Quantity, decimal Cost, decimal? Revenue, CashReportAmounts? Cash);

    private static (decimal Quantity, decimal? Revenue, decimal Cost, int Missing) Aggregate(IEnumerable<ProfitLine> lines)
    {
        decimal quantity = 0, revenue = 0, cost = 0;
        var missing = 0;
        foreach (var line in lines)
        {
            quantity += line.Quantity;
            cost += line.Cost;
            if (line.Revenue is { } amount) revenue += amount;
            else missing++;
        }
        return (quantity,missing == 0 ? revenue : null,cost,missing);
    }

    internal static decimal? NetLine(SubmitRegisterSaleRequest sale, SubmitRegisterReturnRequest? refund,
        Guid product, long previous)
    {
        // A one-item return can be accounted from its own captured total, even for an old sale without prices.
        if (refund is { Lines.Count: 1, HasTotalKopecks: true } && Guid.Parse(refund.Lines[0].ProductId) == product)
            return refund.TotalKopecks - (decimal)refund.BonusPaymentKopecks;
        var price = sale.Pricing?.Lines.SingleOrDefault(l => Guid.Parse(l.ProductId) == product);
        if (price == null) return null;
        var bonus = LineBonus(sale, price);
        if (bonus is null) return null;
        if (refund == null) return price.TotalKopecks - (decimal)bonus.Value;
        var marks = sale.MarkingConfirmation?.Marks.Where(m => Guid.Parse(m.Scan.ProductId) == product)
            .Select(m => m.Scan.DataMatrix).ToArray();
        if (marks is { Length: > 0 })
            return MarkedReturnedAmounts(price.TotalKopecks, 0, 0, marks, refund.MarkingCodes.Select(c => c.DataMatrix).ToHashSet()).Total;
        var bottles = sale.EgaisConfirmation?.Marks.Where(m => Guid.Parse(m.ProductId) == product).Select(m => m.Code).ToArray();
        if (bottles is { Length: > 0 })
            return refund.EgaisConfirmation is { } egais
                ? EgaisReturnedAmounts(price.TotalKopecks, 0, 0, bottles, egais.Marks.Select(m => m.Code).ToHashSet()).Total
                : null;
        var quantity = sale.Lines.Single(l => Guid.Parse(l.ProductId) == product).QuantityMilli;
        var current = refund.Lines.Single(l => Guid.Parse(l.ProductId) == product).QuantityMilli;
        if (quantity <= 0 || current <= 0 || previous < 0 || previous > quantity - current)
            return null;
        var before = Portion(price.TotalKopecks, previous, quantity);
        var after = Portion(price.TotalKopecks, previous + current, quantity);
        return (decimal)after - before - Portion(bonus.Value, after, price.TotalKopecks)
            + Portion(bonus.Value, before, price.TotalKopecks);
    }

    private static long? LineBonus(SubmitRegisterSaleRequest sale, RegisterSaleLinePricing price)
    {
        var lines = sale.Pricing!.Lines;
        var captured = lines.Sum(line => (decimal)line.BonusPaymentKopecks);
        var paid = sale.BonusCard?.PaymentKopecks ?? 0;
        if (sale.BonusCard is null || paid == captured) return price.BonusPaymentKopecks;
        if (captured != 0 || paid < 0 || sale.EgaisConfirmation is not null
            || lines.Any(line => line.TotalKopecks < 0)) return null;
        // The shipped register originally sent ordinary bonuses at document level only.
        // Match its deterministic rounding in receipt order, not a division per product.
        var total = lines.Sum(line => (decimal)line.TotalKopecks);
        if (total <= 0 || total > long.MaxValue || paid > total) return null;
        var before = lines.TakeWhile(line => !ReferenceEquals(line,price)).Sum(line => line.TotalKopecks);
        return AllocateBonus(paid, before, price.TotalKopecks, (long)total);
    }
}
