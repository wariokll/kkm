using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice;

internal interface IOpeningStock
{
    Task<ProductDetails?> ProductAsync(string product);
    Task<InventoryDocument?> DocumentAsync(string id);
    Task<GetBalanceReply> BalanceAsync(string warehouse, string product);
    Task<SyncStockReply> SyncAsync(string warehouse, string epoch, long cursor);
    Task<DocumentReply> ReverseAsync(string original, string id);
}

internal sealed class GrpcOpeningStock(Stock.StockClient stock, CancellationToken token) : IOpeningStock
{
    public Task<ProductDetails?> ProductAsync(string product) => ReadOptionalAsync(() =>
        stock.GetProductAsync(new() { ProductId = product }, cancellationToken: token).ResponseAsync);

    public Task<InventoryDocument?> DocumentAsync(string id) => ReadOptionalAsync(() =>
        stock.GetDocumentAsync(new() { DocumentId = id }, cancellationToken: token).ResponseAsync);

    public Task<GetBalanceReply> BalanceAsync(string warehouse, string product) =>
        stock.GetBalanceAsync(new() { WarehouseId = warehouse, ProductId = product }, cancellationToken: token).ResponseAsync;

    public Task<SyncStockReply> SyncAsync(string warehouse, string epoch, long cursor) =>
        stock.SyncStockAsync(new()
        {
            WarehouseId = warehouse, CacheEpoch = epoch, AfterRevision = cursor, PageSize = 100
        }, cancellationToken: token).ResponseAsync;

    public Task<DocumentReply> ReverseAsync(string original, string id) =>
        stock.ReverseDocumentAsync(new() { ReversesDocumentId = original, DocumentId = id }, cancellationToken: token).ResponseAsync;

    private static async Task<T?> ReadOptionalAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (RpcException error) when (error.StatusCode == StatusCode.NotFound) { return null; }
    }
}

internal sealed class OpeningAudit(IOpeningStock stock, OpeningPackage package)
{
    internal async Task<int> ReconcileAsync(string output)
    {
        var summary = new Sheet("Итог", ["Показатель", "Значение"]);
        var products = new Sheet("Номенклатура", ["Артикул", "UUID товара", "Номенклатура", "Ед.", "Ожидалось", "Факт",
            "Разница", "Результат"]);
        var lots = new Sheet("Партии", ["Артикул", "Партия пакета", "Документ", "Партия в базе", "Ожидалось", "Факт",
            "Цена пакета, ₽", "Цена в базе, ₽", "Годен до по пакету", "Годен до в базе", "Результат"]);
        var warehouse = package.Warehouse.ToString();
        var (snapshot, epoch, cursor, interrupted) = await ScanAsync(warehouse);
        var issues = 0;
        var expectedIds = new HashSet<string>();
        foreach (var group in package.Lots.GroupBy(l => l.Product))
        {
            var first = group.First();
            var id = package.Key("product", first.Product);
            expectedIds.Add(id);
            var card = await stock.ProductAsync(id);
            var balance = await stock.BalanceAsync(warehouse, id);
            var listed = snapshot.GetValueOrDefault(id)?.QuantityMilli ?? 0;
            var expected = group.Sum(lot => (decimal)lot.QuantityMilli);
            var actual = (decimal)balance.QuantityMilli;
            var productIssue = card is null ? "Нет карточки"
                : !OpeningImport.MatchesCard(package, first, card, allowUnconfigured: false) ? "Карточка отличается"
                : listed != actual ? "Остаток менялся при сверке"
                : actual != expected ? "Количество отличается" : "Совпадает";

            if (productIssue != "Совпадает") issues++;
            products.Add(first.Product, id, first.Name, first.Unit, expected / 1000m, actual / 1000m,
                (actual - expected) / 1000m, productIssue);

            var expectedLots = group.ToDictionary(package.Receipt);
            foreach (var row in balance.Lots)
            {
                if (!expectedLots.Remove(row.ReceiptDocumentId, out var item))
                {
                    lots.Add(first.Product, null, row.ReceiptDocumentId, row.LotId,
                        0, row.QuantityMilli / 1000m, null, row.UnitCostKopecks / 100m, null, row.ExpirationDate, "Лишняя партия");
                    issues++;
                    continue;
                }
                var matches = MatchesLot(item, row);
                if (!matches) issues++;
                lots.Add(first.Product, item.Lot, row.ReceiptDocumentId, row.LotId,
                    item.QuantityMilli / 1000m, row.QuantityMilli / 1000m, item.UnitCostKopecks / 100m,
                    row.UnitCostKopecks / 100m, item.Expiry, row.ExpirationDate, matches ? "Совпадает" : "Партия отличается");
            }
            foreach (var (receipt, missing) in expectedLots)
            {
                lots.Add(first.Product, missing.Lot, receipt, null, missing.QuantityMilli / 1000m, 0,
                    missing.UnitCostKopecks / 100m, null, missing.Expiry, null, "Партия отсутствует");
                issues++;
            }
        }

        foreach (var item in snapshot.Values.Where(i => !expectedIds.Contains(i.ProductId) && i.QuantityMilli != 0))
        {
            products.Add(null, item.ProductId, item.Name, item.UnitSymbol, 0, item.QuantityMilli / 1000m,
                item.QuantityMilli / 1000m, "Нет в пакете, но есть остаток");
            issues++;
        }

        var after = await stock.SyncAsync(warehouse, epoch, cursor);
        var changed = interrupted || after.ResetRequired || after.CacheEpoch != epoch || after.NextRevision != cursor || after.Items.Count != 0;
        if (changed) issues++;
        summary.Add("Целевой склад", warehouse);
        summary.Add("Источник", package.Source);
        summary.Add("Стабильность выборки", changed ? "Были изменения; остановите движения и повторите" : "Изменения не обнаружены");
        summary.Add("Номенклатура в пакете", expectedIds.Count);
        summary.Add("Партии в пакете", package.Lots.Length);
        summary.Add("Строки, требующие проверки", issues);
        Export.Write(output, [summary,products,lots]);
        Console.WriteLine($"Сверка склада {warehouse}: расхождений {issues}. Отчёт сохранён.");
        return issues == 0 ? 0 : 3;
    }

    private async Task<(Dictionary<string, StockItem>, string, long, bool)> ScanAsync(string warehouse)
    {
        var cursor = 0L;
        var epoch = "";
        var rows = new Dictionary<string, StockItem>();
        var interrupted = false;
        while (true)
        {
            var page = await stock.SyncAsync(warehouse, epoch, cursor);
            if (page.ResetRequired || (epoch != "" && page.CacheEpoch != epoch)
                || page.NextRevision < cursor || page.HasMore && page.NextRevision == cursor)
                throw new InvalidDataException("Склад изменился во время выгрузки. Сверьте сервер и повторите без движений.");
            foreach (var item in page.Items)
            {
                if (rows.ContainsKey(item.ProductId)) interrupted = true;
                rows[item.ProductId] = item;
            }
            epoch = page.CacheEpoch;
            cursor = page.NextRevision;
            if (!page.HasMore) return (rows, epoch, cursor, interrupted);
        }
    }

    internal async Task<IReadOnlyList<RollbackRow>> PlanAsync()
    {
        var plans = new List<RollbackRow>();
        var warehouse = package.Warehouse.ToString();
        foreach (var group in package.Lots.GroupBy(l => l.Product))
        {
            var productId = package.Key("product", group.Key);
            var balance = await stock.BalanceAsync(warehouse, productId);
            var byReceipt = balance.Lots.ToLookup(l => l.ReceiptDocumentId);
            foreach (var expected in group)
            {
                var receipt = package.Receipt(expected);
                var reversalId = package.Key("opening-reversal-v1", receipt);
                var document = await stock.DocumentAsync(receipt);
                var planStatus = Status(document, byReceipt[receipt], expected, reversalId);
                plans.Add(new RollbackRow(expected.Product, expected.Lot, receipt, reversalId, planStatus));
            }
        }

        return plans;
    }

    internal async Task<int> RollbackAsync(bool apply)
    {
        var rows = await PlanAsync();
        foreach (var row in rows)
            Console.WriteLine($"{row.Receipt}: {row.Product} / {row.Lot}: {Label(row.Status)}");
        var ready = rows.Where(row => row.Status == RollbackStatus.Ready).ToArray();
        var blocked = rows.Count(row => row.Status == RollbackStatus.Blocked);
        Console.WriteLine($"Склад {package.Warehouse}: к сторно {ready.Length}, заблокировано {blocked}, пропусков {rows.Count - ready.Length - blocked}.");
        if (blocked != 0) return 3;
        if (!apply) return 0;

        var confirmed = 0;
        try
        {
            foreach (var row in ready)
            {
                var result = await stock.ReverseAsync(row.Receipt, row.Reversal);
                if (result.DocumentId != row.Reversal)
                    throw new InvalidDataException($"Сервис не подтвердил документ сторно {row.Reversal}.");
                confirmed++;
                Console.WriteLine($"{row.Reversal}: подтверждено сторно {row.Receipt}.");
            }
        }
        finally
        {
            Console.WriteLine($"Подтверждено сторно: {confirmed}/{ready.Length}. При обрыве повторите проверку тем же пакетом.");
        }
        return 0;
    }

    internal static RollbackStatus Status(InventoryDocument? document, IEnumerable<StockLot> active, OpeningLot expected, string reversalId)
    {
        var lots = active.ToArray();
        if (document is null) return lots.Length == 0 ? RollbackStatus.NotImported : RollbackStatus.Blocked;
        if (document.Kind != InventoryDocumentKind.Receipt) return RollbackStatus.Blocked;
        if (document.Status == InventoryDocumentStatus.Reversed && lots.Length == 0)
            return document.ReversedByDocumentId == reversalId ? RollbackStatus.AlreadyReversed : RollbackStatus.OtherReversal;
        return document.Status == InventoryDocumentStatus.Posted && lots.Length == 1 && MatchesLot(expected, lots[0])
            ? RollbackStatus.Ready : RollbackStatus.Blocked;
    }

    private static bool MatchesLot(OpeningLot expected, StockLot lot) =>
        lot.QuantityMilli == expected.QuantityMilli && lot.UnitCostKopecks == expected.UnitCostKopecks
        && lot.ExpirationDate == expected.Expiry && lot.TransferredFromLotId == 0
        && lot.EgaisForm2Id.Length == 0 && lot.ProductionBatchNumber.Length == 0;

    private static string Label(RollbackStatus status) => status switch
    {
        RollbackStatus.Ready => "к сторно",
        RollbackStatus.NotImported => "не проводилось",
        RollbackStatus.AlreadyReversed => "сторно уже подтверждено",
        RollbackStatus.OtherReversal => "сторнировано другим документом",
        _ => "отказ: документ или фактический остаток партии отличается"
    };
}

internal enum RollbackStatus { Ready, NotImported, AlreadyReversed, OtherReversal, Blocked }
internal sealed record RollbackRow(string Product, string Lot, string Receipt, string Reversal, RollbackStatus Status);
