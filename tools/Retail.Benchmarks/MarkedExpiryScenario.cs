using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Marking.V1;
using Retail.Register;

internal static class MarkedExpiryScenario
{
    // This one configured warehouse is exclusive to the disposable test cluster/host.
    public const string Warehouse = "019aba91-7d00-7c5b-8517-a4340d550e6d";
    private const string Participant = "7700000000";
    private const string SupplierInn = "7800000000";
    private const string ExpiryDate = "2031-02-14";
    private const long Amount = 1590;
    private static readonly DateTimeOffset BeforeMidnight = new(2031, 2, 14, 20, 59, 59, TimeSpan.Zero);

    public static async Task RunAsync(Uri address, int gisPort, int piotPort)
    {
        if (!address.IsLoopback || Environment.GetEnvironmentVariable("RETAIL_MARKED_EXPIRY_TEST_CLOCK") is not { } clockFile
            || Environment.GetEnvironmentVariable("ConnectionStrings__Journal") is not { } connectionString
            || new NpgsqlConnectionStringBuilder(connectionString).Host is not ("127.0.0.1" or "localhost"))
        {
            throw new InvalidOperationException("Run marked-expiry with its isolated loopback fixture host and PostgreSQL test database.");
        }

        using var limit = ScenarioBudget.Start(60);
        var token = limit.Token;
        SetTime(BeforeMidnight);
        using var channel = GrpcChannel.ForAddress(address);
        await using var database = NpgsqlDataSource.Create(connectionString);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var marking = new Marking.MarkingClient(admin);
        var accounts = new Accounts.AccountsClient(channel);

        var warehouse = Reference("Marked expiry warehouse", Warehouse);
        var uncontrolled = Reference("Warehouse without a policy");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddWarehouseAsync(uncontrolled, cancellationToken: token);
        var unit = await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = Id(), Name = "Marked expiry unit", Symbol = "шт.", SourceSystem = "marked_expiry_fixture", SourceId = Id()
        }, cancellationToken: token);
        var supplier = await commercial.AddCounterpartyAsync(new AddCounterpartyRequest
        {
            Id = Id(), Name = "Marked expiry supplier", TaxId = SupplierInn, Supplier = true,
            SourceSystem = "marked_expiry_fixture", SourceId = Id()
        }, cancellationToken: token);
        var product = Reference("Marked expiry package");
        product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        var regular = Reference("Ordinary product with a dated lot");
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddProductAsync(regular, cancellationToken: token);
        await stock.ConfigureProductAsync(new ConfigureProductRequest
        {
            ProductId = product.Id, MarkingGroupId = 13,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
        }, cancellationToken: token);
        await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = Id(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = regular.Id, QuantityMilli = 1000, ExpirationDate = ExpiryDate } }
        }, cancellationToken: token);

        var gtin = product.Barcode.PadLeft(14, '0');
        string Code(string serial) => PiotEmulator.Scan(gtin, serial);
        var expired = new IncomingLot(101, ExpiryDate, ["hold-before", "cash-queued", "cash-posted", "late", "expired-local"]);
        var fresh = new IncomingLot(202, "2031-02-15", ["cancel-overlap"]);
        var undated = new IncomingLot(303, "", ["undated"]);
        var notControlled = new IncomingLot(404, ExpiryDate, ["unconfigured-old"]);
        var shipment = Id();
        var otherShipment = Id();
        await using var gis = StartGis(gisPort, new Dictionary<string, object>
        {
            [shipment] = Utd(shipment, gtin, [expired, fresh, undated]),
            [otherShipment] = Utd(otherShipment, gtin, [notControlled])
        });
        await gis.StartAsync(token);
        var piot = new PiotEmulator(new Dictionary<string, int> { [gtin] = 13 });
        await using var verifier = piot.CreateHost(piotPort);
        await verifier.StartAsync(token);

        await ReceiveAsync(shipment, warehouse.Id, [expired, fresh, undated]);
        await ReceiveAsync(otherShipment, uncontrolled.Id, [notControlled]);
        var lots = (await BalanceAsync(product.Id, warehouse.Id)).Lots.ToDictionary(lot => lot.UnitCostKopecks);
        var expiredLot = lots[expired.UnitCost].LotId;
        var freshLot = lots[fresh.UnitCost].LotId;
        var undatedLot = lots[undated.UnitCost].LotId;
        var ordinaryLot = (await BalanceAsync(regular.Id, warehouse.Id)).Lots.Single().LotId;
        var otherLot = (await BalanceAsync(product.Id, uncontrolled.Id)).Lots.Single().LotId;
        Require(lots.Count == 3 && expiredLot != freshLot && lots[expired.UnitCost].ExpirationDate == ExpiryDate
            && lots[fresh.UnitCost].ExpirationDate == fresh.ExpirationDate && lots[undated.UnitCost].ExpirationDate == "",
            "GIS MT receipt creates distinct lots for codes with the same GTIN and keeps explicit dates and NULL");

        var retail = Reference("Marked expiry fixture retail");
        await commercial.AddPriceTypeAsync(retail, cancellationToken: token);
        var vat = new VatRate
        {
            Id = Id(), Code = "expiry-" + Id(), Name = "Marked expiry VAT", EffectiveFrom = "2000-01-01",
            SourceSystem = retail.SourceSystem, SourceId = Id(), Treatment = VatTreatment.Rate
        };
        await commercial.AddVatRateAsync(vat, cancellationToken: token);
        var packagePrice = await SetPriceAsync(product.Id);
        var ordinaryPrice = await SetPriceAsync(regular.Id);
        var directory = Directory.CreateTempSubdirectory("retail-marked-expiry-");
        try
        {
            var cache = new StockCache(Path.Combine(directory.FullName, "stock.db"));
            var login = Environment.GetEnvironmentVariable("RetailAdmin__Login")!;
            var password = Environment.GetEnvironmentVariable("RetailAdmin__Password")!;
            using var checkout = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, login, password, cache, token);
            await checkout.SyncCatalogAsync(cache, token);
            var catalog = await stock.SyncCatalogAsync(new SyncCatalogRequest(), cancellationToken: token);
            var session = await accounts.LoginAsync(new LoginRequest { Login = login, Password = password,
                RegisterId = cache.GetRegisterId().ToString() }, cancellationToken: token);
            var bound = new Stock.StockClient(BenchmarkAccess.Authorized(channel, session));
            var fiscal = new CashFiscalEmulator(Path.Combine(directory.FullName, "fiscal.db"));
            var shift = await fiscal.OpenShiftAsync(Guid.CreateVersion7(),
                new FiscalOperator(Guid.Parse(checkout.User.Id), checkout.User.Login), token);

            var savedRequest = Prepare("hold-before");
            var saved = await AuthorizeAsync(savedRequest);
            Require(Accepted(saved) && await ReservationAsync(savedRequest.Sale.ReceiptId) == $"{expiredLot}:1000",
                "at 20:59:59Z the recorded expiry date is still included in Moscow and reserves the dated lot");

            var alreadyPosted = await IssueAsync("cash-posted");
            await checkout.FlushCashSalesAsync(cache, token);
            var posted = alreadyPosted.ToSaleRequest(cache.FindFiscalConfirmation(alreadyPosted.Id));
            var recorded = await checkout.SubmitSaleAsync(posted, token);
            Require(recorded.Duplicate && recorded.JournalSequence > 0, "the first fiscal receipt is posted before midnight");

            var queued = await IssueAsync("cash-queued");
            var queuedConfirmation = cache.FindFiscalConfirmation(queued.Id);
            Require(queuedConfirmation is not null && cache.ReadCashQueue(checkout.Origin, checkout.User.Id).Pending == 1
                && !(await ReceiptStateAsync(queued.Id.ToString())).Posted, "another original fiscal receipt is deliberately still in the queue");

            var delayed = Prepare("late");
            var inFlight = AuthorizeAsync(delayed);
            try
            {
                await ArrivesAsync(piot.LateRequest, inFlight, token);
                await using var connection = await database.OpenConnectionAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(18750, 1);", connection, transaction);
                await gate.ExecuteNonQueryAsync(token);
                piot.ReleaseLateResponse();
                await WaitForWriteLockAsync(database, inFlight, token);
                // The positive Piot response has returned and the second write is blocked.
                // The next instant is midnight in the configured warehouse, still February 14 UTC.
                SetTime(BeforeMidnight.AddSeconds(1));
                await transaction.CommitAsync(token);
            }
            finally
            {
                piot.ReleaseLateResponse();
            }
            Require(LocalDateRejection(await inFlight) && (await ReceiptStateAsync(delayed.Sale.ReceiptId)).Empty,
                "after waiting for the real stock write lock, the positive Piot response cannot authorize an expired lot");

            var denied = Prepare("expired-local");
            var piotWitness = await marking.CheckCodesAsync(new CheckMarkingCodesRequest
            {
                Codes = { new MarkingCode { ProductId = product.Id, DataMatrix = Code("expired-local") } }
            }, cancellationToken: token);
            Require(piotWitness.Checks.Single().Status == MarkingCheckStatus.Passed,
                "Piot still explicitly passes this same KM; its emulator expiry remains far in the future");
            var calls = piot.Calls;
            Require(LocalDateRejection(await AuthorizeAsync(denied)) && piot.Calls == calls + 1
                && (await ReceiptStateAsync(denied.Sale.ReceiptId)).Empty,
                "at 21:00:00Z a fresh authorization is rejected by the known lot date with no receipt, code, hold, audit or stock write");

            calls = piot.Calls;
            Require(saved.Equals(await AuthorizeAsync(savedRequest)) && piot.Calls == calls
                && await ReservationAsync(savedRequest.Sale.ReceiptId) == $"{expiredLot}:1000",
                "an exact earlier Prepare is replayed unchanged even without a posted fiscal number");
            var postedReplay = await checkout.SubmitSaleAsync(posted, token);
            Require(postedReplay.Duplicate && postedReplay.JournalSequence == recorded.JournalSequence,
                "an already posted fiscal receipt replays at the same journal position after midnight");
            await checkout.FlushCashSalesAsync(cache, token);
            await checkout.FlushCashSalesAsync(cache, token);
            var laterReplay = await checkout.SubmitSaleAsync(queued.ToSaleRequest(queuedConfirmation), token);
            Require(laterReplay.Duplicate && (await ReceiptStateAsync(queued.Id.ToString())).Posted
                && cache.ReadCashQueue(checkout.Origin, checkout.User.Id).Pending == 0
                && (await BalanceAsync(product.Id, warehouse.Id)).Lots.Single(lot => lot.LotId == expiredLot).QuantityMilli == 3000,
                "a previously fiscalized queued receipt still posts once; neither earlier sale is deducted twice");

            var nullDate = Prepare("undated");
            Require(Accepted(await AuthorizeAsync(nullDate)) && await ReservationAsync(nullDate.Sale.ReceiptId) == $"{undatedLot}:1000",
                "known code with no lot date keeps its previous acceptance");
            var outside = Prepare("unconfigured-old", uncontrolled.Id);
            Require(Accepted(await AuthorizeAsync(outside)) && await ReservationAsync(outside.Sale.ReceiptId) == $"{otherLot}:1000",
                "another warehouse without opt-in has no local expiry override");
            var unknown = Prepare("no-received-package");
            await ExpectErrorAsync(AuthorizeAsync(unknown), StatusCode.FailedPrecondition);
            Require((await ReceiptStateAsync(unknown.Sale.ReceiptId)).Empty, "an unknown code is not assigned the expiry of a tracked lot");

            var a = Prepare("cancel-overlap", ordinary: true);
            var b = Prepare("cancel-overlap", ordinary: true);
            calls = piot.Calls;
            var first = CaptureAsync(a);
            var second = CaptureAsync(b);
            try
            {
                await piot.PendingCheckout.WaitAsync(token);
                while (piot.Calls < calls + 2 && !first.IsCompleted && !second.IsCompleted)
                    await Task.Delay(TimeSpan.FromMilliseconds(20), token);
                Require(piot.Calls == calls + 2, "both competing requests complete their preliminary transaction before Piot releases");
            }
            finally
            {
                piot.ReleaseCheckout();
            }
            var decisions = await Task.WhenAll(first, second);
            Require(decisions.Count(item => item == StatusCode.OK) == 1
                && decisions.Count(item => item == StatusCode.FailedPrecondition) == 1,
                "only one competing request acquires an authorization");
            var winner = decisions[0] == StatusCode.OK ? a : b;
            var loser = decisions[0] == StatusCode.OK ? b : a;
            var expected = new[] { ordinaryLot, freshLot }.Order().Select(lot => $"{lot}:1000");
            Require(await ReservationAsync(winner.Sale.ReceiptId) == string.Join(",", expected)
                && (await ReceiptStateAsync(loser.Sale.ReceiptId)).Empty,
                "fresh KM reserves its own lot, and the ordinary dated SKU in the same cart is not filtered");

            PrepareMarkedSaleRequest Prepare(string serial, string? location = null, bool ordinary = false)
            {
                var request = new PrepareMarkedSaleRequest
                {
                    Sale = new SubmitRegisterSaleRequest
                    {
                        ReceiptId = Id(), RegisterId = cache.GetRegisterId().ToString(), CacheEpoch = catalog.CacheEpoch,
                        WarehouseId = location ?? warehouse.Id, Pricing = new RegisterSalePricing { PriceTypeId = retail.Id }
                    },
                    FiscalDeviceId = shift.DeviceId.ToString(), FiscalShiftId = shift.Id.ToString(),
                    Marks = { new RegisterMarkingCode { ProductId = product.Id, DataMatrix = Code(serial) } }
                };
                AddLine(product.Id, packagePrice);
                if (ordinary) AddLine(regular.Id, ordinaryPrice);
                return request;

                void AddLine(string id, string price)
                {
                    request.Sale.Lines.Add(new SaleLine { ProductId = id, QuantityMilli = 1000 });
                    request.Sale.Pricing.Lines.Add(new RegisterSaleLinePricing { ProductId = id, PriceId = price, TotalKopecks = Amount });
                }
            }

            Task<PrepareMarkedSaleReply> AuthorizeAsync(PrepareMarkedSaleRequest request) =>
                bound.PrepareMarkedSaleAsync(request, cancellationToken: token).ResponseAsync;

            async Task<StatusCode> CaptureAsync(PrepareMarkedSaleRequest request)
            {
                try { return Accepted(await AuthorizeAsync(request)) ? StatusCode.OK : StatusCode.Unknown; }
                catch (RpcException error) { return error.StatusCode; }
            }

            async Task<CashReceipt> IssueAsync(string serial)
            {
                var basket = new SaleBasket(cache, checkout.Origin, retail.Id, new DateOnly(2031, 2, 14), warehouse.Id);
                Require((await checkout.ScanMarkingCodeAsync(basket, Code(serial), token)).Line is not null, "marked code added to real cashier basket");
                var receipt = await checkout.SaveCashSaleAsync(cache, basket, warehouse.Id, Amount, fiscal, token);
                await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
                Require(cache.FindFiscalConfirmation(receipt.Id) is not null, "real emulator issues one fiscal document");
                return receipt;
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
        Console.WriteLine("Marked expiry passed: exact accepted lot, Moscow midnight during Piot/write lock, zero rejection side effects, concurrent prepare, legacy replays and posted/queued fiscal receipts.");

        async Task ReceiveAsync(string external, string location, IReadOnlyList<IncomingLot> batch)
        {
            var request = new PostMarkingReceiptRequest
            {
                DocumentId = Id(), WarehouseId = location, SupplierId = supplier.Id,
                Source = new ReadMarkingReceiptRequest { ExternalDocumentId = external, ProductGroup = 13 }
            };
            for (var index = 0; index < batch.Count; index++)
            {
                var lot = batch[index];
                var row = new MarkingReceiptLot { LineNumber = index + 1, ProductId = product.Id,
                    UnitCostKopecks = lot.UnitCost, ExpirationDate = lot.ExpirationDate };
                row.DataMatrices.AddRange(lot.Serials.Select(Code));
                request.Lots.Add(row);
            }
            Require(!(await marking.PostIncomingReceiptAsync(request, cancellationToken: token)).Duplicate, "real GIS MT intake posts the fixture lots");
        }

        async Task<string> SetPriceAsync(string item)
        {
            var id = Id();
            await commercial.SetProductPriceAsync(new ProductPrice
            {
                Id = id, ProductId = item, PriceTypeId = retail.Id, VatCode = vat.Code, IncludesVat = true, AmountKopecks = Amount,
                SourceSystem = retail.SourceSystem, SourceId = Id(), EffectiveFrom = "2000-01-01"
            }, cancellationToken: token);
            return id;
        }

        Task<GetBalanceReply> BalanceAsync(string id, string location) => stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = location, ProductId = id
        }, cancellationToken: token).ResponseAsync;

        async Task<string> ReservationAsync(string receipt)
        {
            await using var query = database.CreateCommand("""
                SELECT coalesce(string_agg(lot_id::text || ':' || quantity_milli::text, ',' ORDER BY lot_id), '')
                FROM inventory_marked_sale_lot WHERE receipt_id = $1;
                """);
            query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse(receipt) });
            return (string)(await query.ExecuteScalarAsync(token))!;
        }

        async Task<ReceiptState> ReceiptStateAsync(string receipt)
        {
            await using var query = database.CreateCommand("""
                SELECT (SELECT count(*) FROM inventory_marked_sale WHERE receipt_id = $1),
                    (SELECT count(*) FROM inventory_marked_sale_code WHERE receipt_id = $1),
                    (SELECT count(*) FROM inventory_marked_sale_lot WHERE receipt_id = $1),
                    (SELECT count(*) FROM inventory_document WHERE id = $1),
                    (SELECT count(*) FROM inventory_movement WHERE document_id = $1),
                    (SELECT count(*) FROM prototype_events WHERE event_id = $1),
                    (SELECT count(*) FROM audit_entry WHERE subject_id = $1);
                """);
            query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse(receipt) });
            await using var rows = await query.ExecuteReaderAsync(token);
            await rows.ReadAsync(token);
            return new ReceiptState(rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3),
                rows.GetInt64(4), rows.GetInt64(5), rows.GetInt64(6));
        }

        void SetTime(DateTimeOffset utc)
        {
            var next = clockFile + ".next";
            File.WriteAllText(next, utc.ToString("O", CultureInfo.InvariantCulture));
            File.Move(next, clockFile, overwrite: true);
        }
    }

    private static async Task ArrivesAsync(Task barrier, Task checkout, CancellationToken token)
    {
        if (await Task.WhenAny(barrier, checkout).WaitAsync(token) == checkout)
        {
            await checkout;
            throw new InvalidOperationException("Prepare ended before reaching the Piot barrier.");
        }
    }

    private static async Task WaitForWriteLockAsync(NpgsqlDataSource data, Task checkout, CancellationToken token)
    {
        while (!checkout.IsCompleted)
        {
            await using var query = data.CreateCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory'
                    AND classid = 18750 AND objid = 1 AND objsubid = 2 AND NOT granted
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database()));
                """);
            if (await query.ExecuteScalarAsync(token) is true) return;
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
        await checkout;
        throw new InvalidOperationException("The second Prepare transaction did not wait for the real stock write lock.");
    }

    private static async Task ExpectErrorAsync(Task task, StatusCode expected)
    {
        try { await task; }
        catch (RpcException error) when (error.StatusCode == expected) { return; }
        throw new InvalidOperationException($"Expected unchanged RPC error {expected}.");
    }

    private static WebApplication StartGis(int port, IReadOnlyDictionary<string, object> documents)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.MapGet("/api/v4/true-api/doc/{id}/info", (string id, HttpContext context) => {
            if (context.Request.Headers.Authorization != "Bearer gis-mt-fixture-only" || context.Request.Query["body"] != "true")
                return Results.Unauthorized();
            return documents.TryGetValue(id, out var document) ? Results.Json(new[] { document }) : Results.NotFound();
        });
        return app;
    }

    private static object Utd(string id, string gtin, IReadOnlyList<IncomingLot> lots) => new
    {
        number = id, receiverInn = Participant, senderInn = SupplierInn, status = "CHECKED_OK", input = true,
        type = "UNIVERSAL_TRANSFER_DOCUMENT", productGroup = new[] { "water" },
        body = new
        {
            upd = "001", updDate = "2031-02-01T00:00:00Z", acceptanceCode = "1", productsTotal = lots.Count,
            products = lots.Select((lot, index) => new
            {
                code = $"02{gtin}37{lot.Serials.Length}", codeType = "OSU", gtin,
                quantity = lot.Serials.Length.ToString(CultureInfo.InvariantCulture), strNum = index + 1
            }).ToArray()
        }
    };

    private static bool Accepted(PrepareMarkedSaleReply reply) => reply.AuthorizationId.Length != 0 && reply.RejectionReason.Length == 0;
    private static bool LocalDateRejection(PrepareMarkedSaleReply reply) =>
        reply.RejectionReason == "expired" && reply.AuthorizationId.Length == 0 && reply.Marks.Count == 0;

    private static AddReferenceRequest Reference(string name, string? id = null) =>
        new() { Id = id ?? Id(), Name = name, SourceSystem = "marked_expiry_fixture", SourceId = Id() };

    private static string Id() => Guid.CreateVersion7().ToString();

    private static void Require(bool condition, string expectation)
    {
        if (!condition) throw new InvalidOperationException("Marked expiry: " + expectation);
    }

    private sealed record IncomingLot(long UnitCost, string ExpirationDate, string[] Serials);
    private sealed record ReceiptState(long Sales, long Codes, long Holds, long Documents, long Movements, long Events, long Audit)
    {
        public bool Empty => Sales == 0 && Codes == 0 && Holds == 0 && Documents == 0 && Movements == 0 && Events == 0 && Audit == 0;
        public bool Posted => Sales == 1 && Codes == 1 && Holds == 0 && Documents == 1 && Movements == 1 && Events == 1;
    }
}
