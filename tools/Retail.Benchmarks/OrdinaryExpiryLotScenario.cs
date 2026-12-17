using System.Buffers.Binary;
using System.Security.Cryptography;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class OrdinaryExpiryLotScenario
{
    internal static async Task RunAsync(Uri address)
    {
        using var limit = ScenarioBudget.Start(45);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var accounts = new Accounts.AccountsClient(admin);
        var stock = new Stock.StockClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var location = Reference("Ordinary lot fixture location");
        var otherLocation = Reference("Ordinary lot other location");
        var sku = Reference("Ordinary lot fixture SKU");
        sku.Barcode = DemoCatalog.BarcodeFor(System.Security.Cryptography.RandomNumberGenerator.GetInt32(1,1_000_000_000));
        var unrelated = Reference("Ordinary lot other SKU");
        var regulated = Reference("Ordinary lot separately marked SKU");
        await stock.AddWarehouseAsync(location,cancellationToken:token);
        await stock.AddWarehouseAsync(otherLocation,cancellationToken:token);
        await stock.AddProductAsync(sku,cancellationToken:token);
        await stock.AddProductAsync(unrelated,cancellationToken:token);
        await stock.AddProductAsync(regulated,cancellationToken:token);

        var piece = await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = Id(), Name = "Ordinary lot fixture piece", Symbol = "шт", SourceSystem = regulated.SourceSystem, SourceId = Id()
        },cancellationToken:token);
        await stock.ConfigureProductAsync(new()
        {
            ProductId = regulated.Id, MarkingGroupId = 8,
            Profile = new ProductProfile { UnitId = piece.Id, QuantityKind = ProductQuantityKind.Piece, RequiresMarking = true }
        },cancellationToken:token);
        await ExpectError(Receipt(regulated.Id,location.Id,3000,"2032-05-02"),StatusCode.FailedPrecondition);
        var expiredId = await Receipt(sku.Id,location.Id,1000,"2032-05-01");
        await Receipt(sku.Id,location.Id,2500,"2032-05-02");
        await Receipt(sku.Id,location.Id,1300,"2032-05-02");
        await Receipt(sku.Id,location.Id,455,"");
        await Receipt(sku.Id,otherLocation.Id,2000,"2032-05-03");
        await Receipt(unrelated.Id,location.Id,1200,"2032-05-04");

        var cashier = await Employee("cashier");
        var manager = await Employee("manager");
        var balance = new GetBalanceRequest { WarehouseId = location.Id, ProductId = sku.Id };
        var posted = await stock.GetBalanceAsync(balance,cancellationToken:token);
        var stockView = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = location.Id },cancellationToken:token);
        var originalAudit = await audit.VerifyChainAsync(new VerifyChainRequest(),cancellationToken:token);
        var request = new ListOrdinaryExpiryLotsRequest
        {
            WarehouseId = location.Id, ProductId = sku.Id, OperationalDate = "2032-05-02",
            InteractionMode = LotExpiryInteractionMode.ManualSelection, PageSize = 2
        };
        var first = await cashier.ListOrdinaryExpiryLotsAsync(request,cancellationToken:token);
        Require(first is { OperationalDate: "2032-05-02", HasMore: true } && first.Lots.Count == 2,
            "collect a bounded first page");
        Require(first.Lots[0] is { ExpirationDate: "2032-05-01", Status: StockLotExpiryStatus.Expired, FreeQuantityMilli: 1000 }
            && first.Lots[1] is { ExpirationDate: "2032-05-02", Status: StockLotExpiryStatus.DatedNotExpired, FreeQuantityMilli: 2500 },
            "decompose mixed expiry including the inclusive boundary");
        Require(first.NextAfterLotId == first.Lots[1].LotId, "cursor uses the last visible lot ID");
        var next = request.Clone();
        next.AfterLotId = first.NextAfterLotId;
        var last = await cashier.ListOrdinaryExpiryLotsAsync(next,cancellationToken:token);
        Require(!last.HasMore && last.Lots.Count == 2
            && last.Lots[0].FreeQuantityMilli == 1300 && last.Lots[1] is
                { ExpirationDate: "", Status: StockLotExpiryStatus.Undated, FreeQuantityMilli: 455 },
            "paging preserves precise amounts and undated records");

        var sameDate = Resolve(request,last.Lots[0].LotCode);
        var found = await cashier.ResolveOrdinaryExpiryLotAsync(sameDate,cancellationToken:token);
        Require(found.OperationalDate == request.OperationalDate && found.Lot.Equals(last.Lots[0])
            && found.Lot.LotCode != first.Lots[1].LotCode && found.Lot.LotId != first.Lots[1].LotId,
            "matching dates and SKU do not make typed codes ambiguous");
        var epoch = Guid.Parse(stockView.CacheEpoch);
        var foundBirth = Guid.Parse(posted.Lots.Single(lot => lot.LotId == found.Lot.LotId).ReceiptDocumentId);
        Require(found.Lot.LotCode == Code(epoch,foundBirth,found.Lot.LotId),
            "the label binds the current installation and the birth document of the exact lot");

        var invalid = sameDate.Clone();
        invalid.OperationalDate = "2032-02-31";
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        invalid = sameDate.Clone();
        invalid.WarehouseId = otherLocation.Id;
        await ExpectError(cashier.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        var differentPage = request.Clone();
        differentPage.WarehouseId = otherLocation.Id;
        Require((await cashier.ListOrdinaryExpiryLotsAsync(differentPage,cancellationToken:token)).Lots.Single().FreeQuantityMilli == 2000,
            "same read role can explicitly list another warehouse, without leaking a selected lot across warehouses");
        invalid.WarehouseId = location.Id;
        invalid.ProductId = unrelated.Id;
        await ExpectError(cashier.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        invalid = sameDate.Clone();
        invalid.LotCode = Code(Guid.NewGuid(),foundBirth,found.Lot.LotId);
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        invalid.LotCode = Code(epoch,Guid.Parse(expiredId),found.Lot.LotId);
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        // Same installation and reused numeric ID, but a different birth UUID, cannot match after restore.
        invalid.LotCode = Code(epoch,foundBirth,long.MaxValue);
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);

        foreach (var code in new[] { sku.Barcode, found.Lot.LotId.ToString(), found.Lot.LotCode + "," + first.Lots[0].LotCode,
            found.Lot.LotCode + " ", "lot1:" + found.Lot.LotCode[5..], "LOT1:FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF:2",
            "LOT1:00000000000000000000000000000000:2",
            $"LOT1:{Guid.Parse(stockView.CacheEpoch):N}:0{found.Lot.LotId}", $"LOT1:{Guid.Parse(stockView.CacheEpoch):N}:9223372036854775808" })
        {
            invalid.LotCode = code;
            await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        }

        invalid = sameDate.Clone();
        invalid.InteractionMode = LotExpiryInteractionMode.SummaryOnly;
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        var wrongMode = request.Clone();
        wrongMode.InteractionMode = LotExpiryInteractionMode.InternalLotCode;
        await ExpectError(stock.ListOrdinaryExpiryLotsAsync(wrongMode,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        wrongMode.InteractionMode = LotExpiryInteractionMode.SummaryOnly;
        await ExpectError(stock.ListOrdinaryExpiryLotsAsync(wrongMode,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        wrongMode.InteractionMode = LotExpiryInteractionMode.ManualSelection;
        wrongMode.PageSize = 101;
        await ExpectError(stock.ListOrdinaryExpiryLotsAsync(wrongMode,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        wrongMode.PageSize = 10;
        wrongMode.AfterLotId = -1;
        await ExpectError(stock.ListOrdinaryExpiryLotsAsync(wrongMode,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);

        var regulatedRequest = request.Clone();
        regulatedRequest.ProductId = regulated.Id;
        await ExpectError(stock.ListOrdinaryExpiryLotsAsync(regulatedRequest,cancellationToken:token).ResponseAsync,StatusCode.FailedPrecondition);
        invalid = Resolve(regulatedRequest,sameDate.LotCode);
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.FailedPrecondition);
        await ExpectError(manager.ListOrdinaryExpiryLotsAsync(request,cancellationToken:token).ResponseAsync,StatusCode.PermissionDenied);
        await ExpectError(manager.ResolveOrdinaryExpiryLotAsync(sameDate,cancellationToken:token).ResponseAsync,StatusCode.PermissionDenied);
        var anonymous = new Stock.StockClient(channel);
        await ExpectError(anonymous.ListOrdinaryExpiryLotsAsync(request,cancellationToken:token).ResponseAsync,StatusCode.Unauthenticated);
        await ExpectError(anonymous.ResolveOrdinaryExpiryLotAsync(sameDate,cancellationToken:token).ResponseAsync,StatusCode.Unauthenticated);

        Require((await stock.GetBalanceAsync(balance,cancellationToken:token)).Equals(posted)
            && (await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = location.Id },cancellationToken:token)).Equals(stockView)
            && (await audit.VerifyChainAsync(new VerifyChainRequest(),cancellationToken:token)).Equals(originalAudit),
            "read methods do not write inventory, stock cursor or audit ledger");

        var depleted = posted.Lots.Single(lot => lot.ReceiptDocumentId == expiredId);
        await stock.PostWriteOffAsync(new()
        {
            DocumentId = Id(), WarehouseId = location.Id, Reason = "Fixture depleted lot",
            Lines = { new StockMovementLine { ProductId = sku.Id, LotId = depleted.LotId, QuantityMilli = 1000 } }
        },cancellationToken:token);
        await ExpectError(stock.ResolveOrdinaryExpiryLotAsync(Resolve(request,first.Lots[0].LotCode),
            cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        Require((await stock.ListOrdinaryExpiryLotsAsync(request,cancellationToken:token)).Lots.All(lot => lot.LotId != depleted.LotId),
            "zero/free depleted lots are omitted and old codes cannot validate them");
        var transfer = await stock.PostTransferAsync(new()
        {
            DocumentId = Id(), FromWarehouseId = location.Id, ToWarehouseId = otherLocation.Id,
            Lines = { new StockMovementLine { ProductId = sku.Id, LotId = found.Lot.LotId, QuantityMilli = 500 } }
        },cancellationToken:token);
        var transferred = (await stock.GetBalanceAsync(new()
        {
            WarehouseId = otherLocation.Id, ProductId = sku.Id
        },cancellationToken:token)).Lots.Single(lot => lot.TransferredFromLotId == found.Lot.LotId);
        var derived = (await stock.ListOrdinaryExpiryLotsAsync(differentPage,cancellationToken:token))
            .Lots.Single(lot => lot.LotId == transferred.LotId);
        Require(derived.LotCode == Code(epoch,Guid.Parse(transfer.DocumentId),transferred.LotId)
            && derived.LotCode != Code(epoch,foundBirth,transferred.LotId)
            && derived is { FreeQuantityMilli: 500, ExpirationDate: "2032-05-02" },
            "a transferred lot binds to its creation transfer, not only the receipt metadata it inherited");
        Require((await stock.ResolveOrdinaryExpiryLotAsync(Resolve(differentPage,derived.LotCode),cancellationToken:token))
            .Lot.Equals(derived),"new transfer lot resolves exactly");

        Console.WriteLine("Ordinary lot expiry checked: exact codes, page boundaries, mixed dates, wrong scope, permissions and read-only state.");

        async Task<string> Receipt(string product,string warehouse,long amount,string expiry)
        {
            var id = Id();
            await stock.PostReceiptAsync(new()
            {
                DocumentId = id, WarehouseId = warehouse, Lines = { new ReceiptLine
                {
                    ProductId = product, QuantityMilli = amount, UnitCostKopecks = 100, ExpirationDate = expiry
                } }
            },cancellationToken:token);
            return id;
        }

        async Task<Stock.StockClient> Employee(string role)
        {
            var password = Guid.NewGuid().ToString();
            var actor = await accounts.CreateUserAsync(new()
            {
                Login = $"lot-{Guid.NewGuid():N}"[..20], Password = password, Roles = { role }
            },cancellationToken:token);
            return new Stock.StockClient(BenchmarkAccess.Authorized(channel,
                await BenchmarkAccess.LoginAsync(channel,address,actor.Login,password,token)));
        }
    }

    private static string Code(Guid epoch,Guid birth,long id)
    {
        var prefix = "LOT1"u8.ToArray();
        var input = new byte[44];
        prefix.CopyTo(input,0);
        Convert.FromHexString(epoch.ToString("N")+birth.ToString("N")).CopyTo(input,4);
        BinaryPrimitives.WriteInt64BigEndian(input.AsSpan(36),id);
        return $"LOT1:{Convert.ToHexStringLower(SHA256.HashData(input).AsSpan(0,16))}:{id}";
    }

    internal static ResolveOrdinaryExpiryLotRequest Resolve(ListOrdinaryExpiryLotsRequest request,string code) => new()
    {
        WarehouseId = request.WarehouseId, ProductId = request.ProductId, OperationalDate = request.OperationalDate,
        InteractionMode = LotExpiryInteractionMode.InternalLotCode, LotCode = code
    };

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = Id(), Name = name, SourceSystem = "ordinary_expiry_lot_fixture", SourceId = Id() };

    private static string Id() => Guid.CreateVersion7().ToString();
    private static async Task ExpectError(Task task,StatusCode code)
    {
        try { await task; }
        catch (RpcException error) when (error.StatusCode == code) { return; }
        throw new InvalidOperationException($"Expected gRPC status {code}.");
    }

    private static void Require(bool condition,string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
