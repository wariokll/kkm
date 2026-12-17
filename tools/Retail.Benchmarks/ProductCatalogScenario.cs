using System.Security.Cryptography;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class ProductCatalogScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);

        var kg = Unit("Килограмм", "кг", 2);
        var pieces = Unit("Штука", "шт.", 0);
        await stock.AddMeasurementUnitAsync(kg, cancellationToken: token);
        await stock.AddMeasurementUnitAsync(pieces, cancellationToken: token);
        Require((await stock.AddMeasurementUnitAsync(kg, cancellationToken: token)).Duplicate, "measurement unit replay");
        var conflict = kg.Clone();
        conflict.QuantityDecimals = 3;
        await ExpectErrorAsync(stock.AddMeasurementUnitAsync(conflict, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);

        var warehouse = Reference("Склад каталога");
        var weighted = Reference("Весовой товар");
        weighted.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        var piece = Reference("Штучный товар");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(weighted, cancellationToken: token);
        await stock.AddProductAsync(piece, cancellationToken: token);
        var legacyReceipt = Receipt(warehouse.Id, weighted.Id, 1250);
        await stock.PostReceiptAsync(legacyReceipt, cancellationToken: token);
        var initial = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id }, cancellationToken: token);
        Require(initial.Items.Single().Barcode == weighted.Barcode && initial.Items[0].QuantityMilli == 1250,
            "legacy barcode and stock before configuration");

        await ExpectErrorAsync(stock.ConfigureProductAsync(Configure(weighted.Id, pieces.Id, ProductQuantityKind.Piece),
            cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
        var weightedProfile = Configure(weighted.Id, kg.Id, ProductQuantityKind.Weighted);
        await stock.ConfigureProductAsync(weightedProfile, cancellationToken: token);
        Require((await stock.ConfigureProductAsync(weightedProfile, cancellationToken: token)).Duplicate, "weighted profile replay");
        var pieceProfile = Configure(piece.Id, pieces.Id, ProductQuantityKind.Piece);
        await stock.ConfigureProductAsync(pieceProfile, cancellationToken: token);
        var rejectedPiece = Receipt(warehouse.Id, piece.Id, 1500);
        await ExpectErrorAsync(stock.PostReceiptAsync(rejectedPiece, cancellationToken: token).ResponseAsync,
            StatusCode.InvalidArgument);
        rejectedPiece.Lines[0].QuantityMilli = 2000;
        await stock.PostReceiptAsync(rejectedPiece, cancellationToken: token);
        Require((await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = piece.Id },
            cancellationToken: token)).QuantityMilli == 2000, "fractional piece rollback and corrected retry");
        pieceProfile.Profile.RequiresMarking = true;
        pieceProfile.Profile.Alcohol = new AlcoholDetails
        {
            Kind = "Вино", VolumeMilliliters = 750, StrengthHundredthsPercent = 1250, ProductKindCode = "040"
        };
        await stock.ConfigureProductAsync(pieceProfile, cancellationToken: token);
        var details = await stock.GetProductAsync(new GetProductRequest { ProductId = piece.Id }, cancellationToken: token);
        Require(details.Unit.Symbol == "шт." && details.Unit.QuantityDecimals == 0
            && details.Profile.Equals(pieceProfile.Profile), "product profile and alcohol attributes");

        var rejectedWeight = new PostSaleRequest
        {
            WarehouseId = warehouse.Id, DocumentId = NewId(),
            Lines = { new SaleLine { ProductId = weighted.Id, QuantityMilli = 251 } }
        };
        await ExpectErrorAsync(stock.PostSaleAsync(rejectedWeight, cancellationToken: token).ResponseAsync,
            StatusCode.InvalidArgument);
        Require((await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = weighted.Id },
            cancellationToken: token)).QuantityMilli == 1250, "excess weight precision rejected");

        var alias = new AddProductBarcodeRequest
        {
            ProductId = weighted.Id, Barcode = RandomNumberGenerator.GetInt32(10_000_000, 99_999_999).ToString(),
            SourceSystem = "catalog_test", SourceId = NewId()
        };
        await stock.AddProductBarcodeAsync(alias, cancellationToken: token);
        Require((await stock.AddProductBarcodeAsync(alias, cancellationToken: token)).Duplicate, "barcode replay");
        var reused = alias.Clone();
        reused.ProductId = piece.Id;
        reused.SourceId = NewId();
        await ExpectErrorAsync(stock.AddProductBarcodeAsync(reused, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);
        var conflictingProduct = Reference("Повторный код");
        conflictingProduct.Barcode = alias.Barcode;
        await ExpectErrorAsync(stock.AddProductAsync(conflictingProduct, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);
        await ExpectErrorAsync(stock.GetProductAsync(new GetProductRequest { ProductId = conflictingProduct.Id },
            cancellationToken: token).ResponseAsync, StatusCode.NotFound);
        var resolved = await stock.FindProductByBarcodeAsync(new FindProductByBarcodeRequest { Barcode = alias.Barcode },
            cancellationToken: token);
        Require(resolved.Id == weighted.Id && resolved.PrimaryBarcode == weighted.Barcode
            && resolved.Barcodes.Any(item => item.Value == alias.Barcode && item.SourceId == alias.SourceId),
            "lookup and barcode provenance");

        var login = "catalog-" + Guid.NewGuid().ToString("N")[..12];
        var password = Guid.NewGuid().ToString("N");
        await new Accounts.AccountsClient(admin).CreateUserAsync(new CreateUserRequest
        {
            Login = login, Password = password, Roles = { "cashier" }
        }, cancellationToken: token);
        var session = await BenchmarkAccess.LoginAsync(channel, address, login, password, token);
        var cashier = new Stock.StockClient(BenchmarkAccess.Authorized(channel, session));
        await ExpectErrorAsync(cashier.ConfigureProductAsync(pieceProfile, cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);
        Require((await cashier.ListMeasurementUnitsAsync(new ListMeasurementUnitsRequest(), cancellationToken: token))
            .Units.Any(item => item.Id == kg.Id && item.SourceId == kg.SourceId), "cashier reads units");

        var temporary = Directory.CreateTempSubdirectory("retail-catalog-");
        try
        {
            using var register = await RegisterSession.SignInAsync(address.AbsoluteUri, login, password, token);
            var path = Path.Combine(temporary.FullName, "stock-cache.db");
            CreatePreviousCache(path, register.Origin, warehouse.Id, initial);
            var cache = new StockCache(path);
            Require(cache.Find(register.Origin, warehouse.Id, weighted.Barcode).Single().QuantityMilli == 1250,
                "previous SQLite cache survives migration");
            await register.SyncAsync(cache, warehouse.Id, token);
            var synced = cache.Find(register.Origin, warehouse.Id, alias.Barcode).Single();
            Require(synced.ProductId == weighted.Id && synced.QuantityMilli == 1250 && synced.UnitSymbol == "кг",
                "catalog-only updates reach the cashier cache");
            Require(cache.Find(register.Origin, warehouse.Id, piece.Name).Single().UnitSymbol == "шт.",
                "piece unit in cashier cache");

            rejectedWeight.Lines[0].QuantityMilli = 250;
            await stock.PostSaleAsync(rejectedWeight, cancellationToken: token);
            await register.SyncAsync(cache, warehouse.Id, token);
            Require(cache.Find(register.Origin, warehouse.Id, alias.Barcode).Single().QuantityMilli == 1000,
                "valid weighted sale uses the previously rejected document ID");
            await ExpectErrorAsync(stock.ConfigureProductAsync(Configure(weighted.Id, pieces.Id, ProductQuantityKind.Piece),
                cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }

        Console.WriteLine("Catalog checks passed: units, precision, product profiles, barcode aliases, permissions and cache migration.");
    }

    private static void CreatePreviousCache(string path, string server, string warehouse, SyncStockReply initial)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE stock_cursor (
                server TEXT NOT NULL, warehouse TEXT NOT NULL, epoch TEXT NOT NULL,
                revision INTEGER NOT NULL, last_sync TEXT,
                PRIMARY KEY (server, warehouse)
            );
            CREATE TABLE cached_stock (
                server TEXT NOT NULL, warehouse TEXT NOT NULL, product TEXT NOT NULL,
                name TEXT NOT NULL, barcode TEXT NOT NULL, quantity_milli INTEGER NOT NULL,
                PRIMARY KEY (server, warehouse, product)
            );
            INSERT INTO stock_cursor (server, warehouse, epoch, revision) VALUES ($server, $warehouse, $epoch, $revision);
            INSERT INTO cached_stock VALUES ($server, $warehouse, $product, $name, $barcode, $quantity);
            """;
        var item = initial.Items.Single();
        command.Parameters.AddWithValue("$server", server);
        command.Parameters.AddWithValue("$warehouse", warehouse);
        command.Parameters.AddWithValue("$epoch", initial.CacheEpoch);
        command.Parameters.AddWithValue("$revision", initial.NextRevision);
        command.Parameters.AddWithValue("$product", item.ProductId);
        command.Parameters.AddWithValue("$name", item.Name);
        command.Parameters.AddWithValue("$barcode", item.Barcode);
        command.Parameters.AddWithValue("$quantity", item.QuantityMilli);
        command.ExecuteNonQuery();
    }

    private static AddMeasurementUnitRequest Unit(string name, string symbol, int decimals) => new()
    {
        Id = NewId(), Name = name, Symbol = symbol, QuantityDecimals = decimals,
        SourceSystem = "catalog_test", SourceId = NewId()
    };

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "catalog_test", SourceId = NewId() };

    private static ConfigureProductRequest Configure(string product, string unit, ProductQuantityKind kind) =>
        new() { ProductId = product, Profile = new ProductProfile { UnitId = unit, QuantityKind = kind } };

    private static PostReceiptRequest Receipt(string warehouse, string product, long quantity) => new()
    {
        DocumentId = NewId(), WarehouseId = warehouse, Lines = { new ReceiptLine { ProductId = product, QuantityMilli = quantity } }
    };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static async Task ExpectErrorAsync(Task response, StatusCode expected)
    {
        try
        {
            await response;
        }
        catch (RpcException exception) when (exception.StatusCode == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected gRPC status {expected}.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Product catalog check failed: {description}.");
        }
    }
}
