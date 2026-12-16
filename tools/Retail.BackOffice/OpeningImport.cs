using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;

namespace Retail.BackOffice;

internal sealed class OpeningImport(Stock.StockClient stock, OpeningPackage package, CancellationToken token)
{
    internal static async Task<int> ExecuteAsync(Uri endpoint, OpeningPackage package, string mode, CancellationToken token, string? output = null)
    {
        if (endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback)
            || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidDataException("Сервер: HTTPS или HTTP на локальном компьютере, без реквизитов в URL.");

        using var channel = GrpcChannel.ForAddress(endpoint,
            new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false } });
        var session = await new Accounts.AccountsClient(channel).LoginAsync(new LoginRequest
        {
            Login = Program.Setting("RetailMigration__Login"), Password = Program.Setting("RetailMigration__Password")
        }, cancellationToken: token);
        var invoker = channel.Intercept(h => { h.Add("authorization", "Bearer " + session.Token); return h; });
        try
        {
            var worker = new OpeningImport(new Stock.StockClient(invoker), package, token);
            return await worker.RunAsync(mode, output);
        }
        finally
        {
            try
            {
                await new Accounts.AccountsClient(invoker).LogoutAsync(new LogoutRequest(), deadline: DateTime.UtcNow.AddSeconds(5));
            }
            catch (RpcException) { Console.Error.WriteLine("Не удалось подтвердить выход из сеанса."); }
        }
    }

    private async Task<int> RunAsync(string mode, string? output)
    {
        var warehouse = package.Warehouse.ToString();
        var warehouses = await stock.ListWarehousesAsync(new(), cancellationToken: token);
        if (!warehouses.Warehouses.Any(w => w.Id == warehouse)) throw new InvalidDataException("Склад не найден.");
        var audit = new OpeningAudit(new GrpcOpeningStock(stock, token), package);
        if (mode == "reconcile") return await audit.ReconcileAsync(output!);
        if (mode is "rollback-plan" or "rollback") return await audit.RollbackAsync(mode == "rollback");

        var created = 0;
        var duplicates = 0;
        var issues = 0;
        var groups = package.Lots.GroupBy(l => l.Product).ToArray();
        if (mode == "import")
        {
            foreach (var unit in package.Lots.Select(l => l.Unit).Distinct())
            {
                await stock.AddMeasurementUnitAsync(new()
                {
                    Id = package.Key("unit", unit), Symbol = unit, Name = unit == "шт" ? "Штука" : "Килограмм",
                    SourceSystem = package.Source, SourceId = unit, QuantityDecimals = unit == "шт" ? 0 : 3
                }, cancellationToken: token);
            }
        }
        foreach (var group in groups)
        {
            var first = group.First();
            var id = package.Key("product", first.Product);
            try
            {
                if (mode == "import")
                {
                    await stock.AddProductAsync(new()
                    {
                        Id = id, SourceSystem = package.Source, SourceId = first.Product,
                        Name = first.Name, Barcode = first.Barcode
                    }, cancellationToken: token);
                }
                var existing = await stock.GetProductAsync(new() { ProductId = id }, cancellationToken: token);
                var profile = ProfileFor(package, first);
                if (!MatchesCard(package, first, existing, allowUnconfigured: mode == "import"))
                {
                    if (mode == "verify")
                    {
                        Console.Error.WriteLine($"Артикул {first.Product}: карточка отличается.");
                        issues++;
                        continue;
                    }
                    throw new InvalidDataException($"Артикул {first.Product}: карточка отличается, перезапись запрещена.");
                }
                if (existing.Profile == null)
                {
                    if (mode != "import") throw new InvalidDataException($"Артикул {first.Product}: нет единицы учёта.");
                    await stock.ConfigureProductAsync(new() { ProductId = id, Profile = profile }, cancellationToken: token);
                }

                if (mode == "import")
                {
                    foreach (var lot in group)
                    {
                        var reply = await stock.PostReceiptAsync(new()
                        {
                            DocumentId = package.Receipt(lot), WarehouseId = warehouse,
                            Lines = { new ReceiptLine { ProductId = id, QuantityMilli = lot.QuantityMilli,
                                UnitCostKopecks = lot.UnitCostKopecks, ExpirationDate = lot.Expiry } }
                        }, cancellationToken: token);
                        if (reply.Duplicate) duplicates++; else created++;
                    }
                }
                var balance = await stock.GetBalanceAsync(new() { WarehouseId = warehouse, ProductId = id }, cancellationToken: token);
                foreach (var error in Reconcile(package, group, balance))
                {
                    Console.Error.WriteLine(error);
                    issues++;
                }
            }
            catch (RpcException e) when (mode == "verify" && e.StatusCode == StatusCode.NotFound)
            {
                Console.Error.WriteLine($"Артикул {first.Product}: нет данных в базе.");
                issues++;
            }
            catch (RpcException)
            {
                Console.Error.WriteLine($"Артикул {first.Product}: обработка остановлена. Новых партий: {created}, повторов: {duplicates}.");
                throw;
            }
        }
        Console.WriteLine($"Склад {warehouse}: артикулов {groups.Length}, новых партий {created}, повторов {duplicates}, расхождений {issues}.");
        return issues == 0 ? 0 : 3;
    }

    private static ProductProfile ProfileFor(OpeningPackage package, OpeningLot lot) => new()
    {
        UnitId = package.Key("unit", lot.Unit),
        QuantityKind = lot.Unit == "шт" ? ProductQuantityKind.Piece : ProductQuantityKind.Weighted
    };

    internal static bool MatchesCard(OpeningPackage package, OpeningLot lot, ProductDetails card, bool allowUnconfigured) =>
        !card.EgaisAlcohol && !card.RequiresEgaisMark && card.MarkingGroupId == 0
        && (card.Profile is null ? allowUnconfigured : card.Profile.Equals(ProfileFor(package, lot)))
        && card.Name == lot.Name && card.PrimaryBarcode == lot.Barcode
        && card.SourceId == lot.Product && card.SourceSystem == package.Source;

    internal static IEnumerable<string> Reconcile(OpeningPackage package, IEnumerable<OpeningLot> group, GetBalanceReply actual)
    {
        var expected = group.ToDictionary(package.Receipt);
        foreach (var row in actual.Lots)
        {
            if (!expected.Remove(row.ReceiptDocumentId, out var lot))
                yield return $"Артикул {group.First().Product}: лишняя партия {row.LotId}.";
            else if (row.QuantityMilli != lot.QuantityMilli || row.UnitCostKopecks != lot.UnitCostKopecks ||
                row.ExpirationDate != lot.Expiry)
                yield return $"Артикул {lot.Product}, партия {lot.Lot}: количество {lot.QuantityMilli / 1000m} → {row.QuantityMilli / 1000m}, " +
                    $"себестоимость {lot.UnitCostKopecks / 100m} → {row.UnitCostKopecks / 100m}, годен до {lot.Expiry} → {row.ExpirationDate}.";
        }
        foreach (var missing in expected.Values) yield return $"Артикул {missing.Product}: нет партии {missing.Lot}.";
    }
}
