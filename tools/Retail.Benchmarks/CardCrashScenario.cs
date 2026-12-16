using System.Diagnostics;
using System.Security.Cryptography;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class CardCrashScenario
{
    private const string KeyVariable = "RETAIL_CARD_CRASH_SYNTHETIC_KEY";
    private const string PinVariable = "RETAIL_CARD_CRASH_SYNTHETIC_PIN";
    private const string CheckpointPrefix = "card-crash-checkpoint:";
    private const long Amount = 1234;
    private const long InitialStock = 3000;

    public static async Task RunAsync(Uri address)
    {
        if (!address.IsLoopback) throw new ArgumentException("Run the crash fixture against a local test server only.");
        using var limit = ScenarioBudget.Start(60);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var accounts = new Accounts.AccountsClient(admin);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var suffix = NewId()[^10..];
        var author = await CreateCashierAsync("first", "0342");
        var next = await CreateCashierAsync("next", "0708");
        var warehouse = Reference("Crash warehouse " + suffix);
        var product = Reference("Crash product " + suffix);
        product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        var type = Reference("Crash retail " + suffix);
        var vat = "CRASH-" + suffix;
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        await commercial.AddPriceTypeAsync(type, cancellationToken: token);
        await commercial.AddVatRateAsync(new VatRate
        {
            Id = NewId(), Code = vat, Name = "Crash test VAT", SourceSystem = type.SourceSystem, SourceId = NewId(),
            Treatment = VatTreatment.Rate, RateBasisPoints = 1000, EffectiveFrom = "2000-01-01"
        }, cancellationToken: token);
        await commercial.SetProductPriceAsync(new ProductPrice
        {
            Id = NewId(), ProductId = product.Id, PriceTypeId = type.Id, SourceSystem = type.SourceSystem, SourceId = NewId(),
            VatCode = vat, AmountKopecks = Amount, IncludesVat = true, EffectiveFrom = "2000-01-01"
        }, cancellationToken: token);
        await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = InitialStock } }
        }, cancellationToken: token);

        var directory = Directory.CreateTempSubdirectory("retail-card-crash-");
        try
        {
            // Each participant reopens the same real SQLite ledgers, not the cash process's objects.
            var files = new FixtureFiles(directory.FullName);
            var cache = new StockCache(files.Cash);
            var registerId = cache.GetRegisterId();
            var terminalKey = (await accounts.ProvisionRegisterTerminalAsync(new ProvisionRegisterTerminalRequest
            {
                RegisterId = registerId.ToString()
            }, cancellationToken: token)).TerminalKey;

            var origin = address.GetLeftPart(UriPartial.Authority);
            var fiscal = new CashFiscalEmulator(files.Fiscal);
            var actor = new FiscalOperator(Guid.Parse(author.Id), author.Login);
            var shift = await fiscal.OpenShiftAsync(Guid.CreateVersion7(), actor, token);
            var date = new DateOnly(2030, 1, 1);
            Guid receiptId;
            using (var setup = await RegisterSession.LoginWithPinAsync(address, registerId, terminalKey, author.Id, "0342", token))
            {
                await setup.SyncCatalogAsync(cache, token);
                var basket = new SaleBasket(cache, origin, type.Id, date, warehouse.Id);
                basket.AddBarcode(product.Barcode, 1000);
                cache.HoldBasket(basket, warehouse.Id, setup.User);
                receiptId = basket.ReceiptId;
                await setup.SignOutPinAsync(token);
            }
            await KillAtBoundaryAsync(address, files, receiptId, author.Id, terminalKey, "0342", "before-debit", token);
            cache = new StockCache(files.Cash);
            var terminal = new CardTerminalEmulator(files.Terminal);
            var before = RequirePending(cache);
            var requestBefore = ToTerminalRequest(before);
            Require(await terminal.FindAsync(requestBefore, token) is null && await BalanceAsync() == InitialStock,
                "after kill before debit, only the cash intent is durable; the terminal and server are unchanged");
            using (var observer = await RegisterSession.LoginWithPinAsync(address, registerId, terminalKey, next.Id, "0708", token))
            {
                await observer.ReconcilePreviousCardPaymentsAsync(cache, terminal, token);
                Require(RequirePending(cache).TerminalOperationId == before.TerminalOperationId
                    && await terminal.FindAsync(requestBefore, token) is null,
                    "next cashier querying the unknown outcome cannot start a debit or consume the held receipt");
                await observer.SignOutPinAsync(token);
            }
            using (var reopened = await RegisterSession.LoginWithPinAsync(address, registerId, terminalKey, author.Id, "0342", token))
            {
                var cancelled = await cache.RecoverCardSaleAsync(origin, reopened.User.Id, terminal, cancel: true, token);
                Require(cancelled is { Status: CardPaymentStatus.Cancelled, Receipt: null }
                    && await terminal.PayAsync(requestBefore, token) is { Status: CardPaymentStatus.Cancelled }
                    && cache.FindPendingCardSale(origin, author.Id) is null
                    && cache.ListHeldBaskets(origin, reopened.User).Single().Id == receiptId,
                    "cancelling the unknown intent keeps the same draft and prevents delayed debit");
                await reopened.SignOutPinAsync(token);
            }

            var auditStart = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
            Require(auditStart.Valid, "audit chain starts intact");
            await KillAtBoundaryAsync(address, files, receiptId, author.Id, terminalKey, "0342", "after-debit", token);
            cache = new StockCache(files.Cash);
            terminal = new CardTerminalEmulator(files.Terminal);
            fiscal = new CashFiscalEmulator(files.Fiscal);
            var after = RequirePending(cache);
            var requestAfter = ToTerminalRequest(after);
            Require(requestAfter.OperationId != requestBefore.OperationId && requestAfter.AmountKopecks == Amount
                && await terminal.FindAsync(requestAfter, token) is { Status: CardPaymentStatus.Approved }
                && (await fiscal.ReadXReportAsync(shift.Id, actor, token)).SaleCount == 0 && await BalanceAsync() == InitialStock,
                "after kill following debit, the terminal has one approval; the stock, fiscal journal and receipt queue have not advanced");

            // The relay opens a fresh PIN session after the kill; the selling cashier never signs in again.
            using var relay = await RegisterSession.LoginWithPinAsync(address, registerId, terminalKey, next.Id, "0708", token);
            await relay.ReconcilePreviousCardPaymentsAsync(cache, terminal, token);
            await relay.ReconcilePreviousCardPaymentsAsync(cache, terminal, token);
            var paid = cache.FindCashReceipt(receiptId);
            Require(paid is not null && paid.CashierId == author.Id && paid.RegisterId == registerId && paid.ShiftId == shift.Id
                && paid.TerminalOperationId == requestAfter.OperationId && paid.CardTotalKopecks == Amount && paid.CashTotalKopecks == 0
                && cache.FindPendingCardSale(origin, author.Id) is null && cache.ListHeldBaskets(origin, author).Count == 0
                && cache.ReadCashQueue(origin, author.Id) is { Pending: 1, AwaitingFiscalization: 1 },
                "the next PIN cashier recovers the author's approval once under the original held UUID, with one outbox event");
            await relay.FlushCashSalesAsync(cache, token);
            Require(await BalanceAsync() == InitialStock && cache.FindFiscalConfirmation(receiptId) is null,
                "approved but not yet fiscalized receipt cannot reach stock");
            await KillAtBoundaryAsync(address, files, receiptId, next.Id, terminalKey, "0708", "after-fiscal", token);
            cache = new StockCache(files.Cash);
            fiscal = new CashFiscalEmulator(files.Fiscal);
            Require((await fiscal.ReadXReportAsync(shift.Id, actor, token)).SaleCount == 1
                && cache.FindFiscalConfirmation(receiptId) is null && cache.ReadCashQueue(origin, author.Id) is { Pending: 1, AwaitingFiscalization: 1 },
                "after kill during fiscalization, the device committed the receipt but the cash acknowledgement is still missing");
            var externalConfirmation = await fiscal.FiscalizeSaleAsync(paid!, token);
            await relay.FlushCashSalesAsync(cache, token);
            Require(await BalanceAsync() == InitialStock, "the crash after fiscal commit cannot release the unacknowledged outbox item");
            await relay.FiscalizeCashSalesAsync(cache, fiscal, token);
            Require(externalConfirmation.ShiftId == shift.Id && cache.FindFiscalConfirmation(receiptId) == externalConfirmation
                && (await fiscal.ReadXReportAsync(shift.Id, actor, token)) is
                    { SaleCount: 1, CardPaidKopecks: Amount, TotalKopecks: Amount, Drawer.BalanceKopecks: 0 },
                "recovery issues one fiscal document, one card takings line and no drawer cash");
            await Task.WhenAll(relay.FlushCashSalesAsync(cache, token), relay.FlushCashSalesAsync(new StockCache(files.Cash), token));
            await relay.SyncAsync(cache, warehouse.Id, token);
            Require(await BalanceAsync() == InitialStock - 1000 && cache.ReadCashQueue(origin, author.Id).Pending == 0
                && cache.Find(origin, warehouse.Id, product.Barcode).Single().QuantityMilli == InitialStock - 1000,
                "concurrent replay applies exactly one stock deduction, clears the outbox and refreshes the register cache");
            var entries = (await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = auditStart.CheckedEntries },
                cancellationToken: token)).Entries.Where(entry => entry.SubjectId == receiptId.ToString() && entry.Action == "event.appended").ToArray();
            Require(entries.Length == 1 && entries[0].ActorId == author.Id,
                "server journal records exactly one posting attributed to the actual selling cashier, not the relay");
            Require(CountApprovedPayments(files.Terminal, receiptId) == 1, "SQLite terminal journal contains exactly one approval for the receipt");
            var z = await cache.CloseCashShiftAsync(shift.Id, new FiscalOperator(Guid.Parse(next.Id), next.Login), fiscal, token);
            Require(z.IsClosing && z.SaleCount == 1 && z.CardPaidKopecks == Amount && z.Drawer.BalanceKopecks == 0,
                "the next cashier closes the original shift with exact totals");

            Console.WriteLine("Card crash passed: OS killed cashier before debit, after debit and after fiscal commit; durable original receipt, one debit, one fiscal document, one stock deduction and original audit author.");

            CashReceipt RequirePending(StockCache reopened)
            {
                var pending = reopened.FindPendingCardSale(origin, author.Id);
                Require(pending is not null && pending.Id == receiptId && pending.CashierId == author.Id
                    && pending.RegisterId == registerId && pending.ShiftId == shift.Id && pending.TerminalOperationId.HasValue
                    && reopened.FindCashReceipt(receiptId) is null && reopened.FindFiscalConfirmation(receiptId) is null
                    && reopened.ReadCashQueue(origin, author.Id).Pending == 0,
                    "crash leaves an unsettled card intent and no paid receipt, fiscal document or outbox event");
                return pending!;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task<User> CreateCashierAsync(string label, string pin)
        {
            var employee = await accounts.CreateUserAsync(new CreateUserRequest
            {
                Login = $"crash-{label}-{suffix}", Password = NewId(), Roles = { "cashier" }
            }, cancellationToken: token);
            await accounts.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = employee.Id, DisplayName = employee.Login, Pin = pin },
                cancellationToken: token);
            return employee;
        }

        async Task<long> BalanceAsync() => (await stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product.Id
        }, cancellationToken: token)).QuantityMilli;
    }

    private static async Task KillAtBoundaryAsync(Uri address, FixtureFiles files, Guid receiptId, string authorId, string terminalKey,
        string pin, string boundary, CancellationToken token)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Benchmark executable not found.");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(CardCrashScenario).Assembly.Location);
        foreach (var argument in new[] { "card-crash-fixture", address.AbsoluteUri, files.Directory, receiptId.ToString(), authorId, boundary })
            start.ArgumentList.Add(argument);
        start.Environment[KeyVariable] = terminalKey;
        start.Environment[PinVariable] = pin;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Crash fixture process did not start.");
        try
        {
            var checkpoint = await child.StandardOutput.ReadLineAsync(token);
            if (checkpoint != CheckpointPrefix + boundary)
            {
                var error = checkpoint is null ? await child.StandardError.ReadToEndAsync(token) : "";
                throw new InvalidOperationException($"Child did not reach the {boundary} checkpoint. {error}");
            }
            Require(!child.HasExited, "child is still blocked inside the device call before being killed");
            child.Kill();
            await child.WaitForExitAsync(token);
            Require(child.ExitCode != 0, "child was stopped by the OS, not a successful checkout exit");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync();
            }
        }
    }

    internal static async Task RunChildAsync(Uri address, string directory, Guid receiptId, string authorId, string boundary)
    {
        if (!address.IsLoopback || Environment.GetEnvironmentVariable(KeyVariable) is not { Length: > 0 } key
            || Environment.GetEnvironmentVariable(PinVariable) is not { Length: > 0 } pin)
            throw new InvalidOperationException("The child requires credentials from the isolated crash fixture.");
        var files = new FixtureFiles(directory);
        var cache = new StockCache(files.Cash);
        using var cashier = await RegisterSession.LoginWithPinAsync(address, cache.GetRegisterId(), key, authorId, pin, CancellationToken.None);
        var fiscal = new CashFiscalEmulator(files.Fiscal);
        if (boundary == "after-fiscal")
        {
            await cashier.FiscalizeCashSalesAsync(cache, new CrashBoundaryFiscal(fiscal, receiptId), CancellationToken.None);
            throw new InvalidOperationException("The crash fixture must never complete the fiscal call.");
        }

        var draft = cache.ListHeldBaskets(cashier.Origin, cashier.User).Single(item => item.Id == receiptId);
        var basket = cache.OpenHeldBasket(cashier.Origin, cashier.User, receiptId, draft.Revision, new DateOnly(2030, 1, 1));
        await cache.PayByCardAsync(basket, draft.WarehouseId, cashier.User,
            fiscal, new CrashBoundaryTerminal(new CardTerminalEmulator(files.Terminal), boundary),
            CancellationToken.None, cashier);
        throw new InvalidOperationException("The crash fixture must never complete the payment call.");
    }

    private static long CountApprovedPayments(string path, Guid receipt)
    {
        using var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        sql.Open();
        using var query = sql.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM terminal_payment WHERE receipt = $receipt AND status = $approved;";
        query.Parameters.AddWithValue("$receipt", receipt.ToString());
        query.Parameters.AddWithValue("$approved", (int)CardPaymentStatus.Approved);
        return (long)query.ExecuteScalar()!;
    }

    private static CardPaymentRequest ToTerminalRequest(CashReceipt receipt) =>
        new(receipt.TerminalOperationId!.Value, receipt.Id, receipt.RegisterId, receipt.TotalKopecks);

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "card_crash_fixture", SourceId = NewId() };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static void Require(bool condition, string expectation)
    {
        if (!condition) throw new InvalidOperationException("Card crash: " + expectation);
    }

    private sealed record FixtureFiles(string Directory)
    {
        public string Cash => Path.Combine(Directory, "cash.db");
        public string Fiscal => Path.Combine(Directory, "fiscal.db");
        public string Terminal => Path.Combine(Directory, "terminal.db");
    }

    private sealed class CrashBoundaryTerminal(CardTerminalEmulator inner, string boundary) : ICardTerminal
    {
        public async Task<CardPaymentResult> PayAsync(CardPaymentRequest request, CancellationToken token)
        {
            if (boundary == "after-debit")
            {
                var result = await inner.PayAsync(request, token);
                Require(result.Status == CardPaymentStatus.Approved, "terminal must commit the approval before reporting checkpoint");
            }
            return await WaitForKillAsync<CardPaymentResult>(boundary, token);
        }

        public Task<CardPaymentResult?> FindAsync(CardPaymentRequest request, CancellationToken token) => inner.FindAsync(request, token);
        public Task<CardPaymentResult> CancelAsync(CardPaymentRequest request, CancellationToken token) => inner.CancelAsync(request, token);
    }
    private sealed class CrashBoundaryFiscal(CashFiscalEmulator inner, Guid expectedReceipt) : ICashFiscalDevice
    {
        public async Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token)
        {
            Require(receipt.Id == expectedReceipt, "fiscal fixture reached the exact recovered sale");
            await inner.FiscalizeSaleAsync(receipt, token);
            return await WaitForKillAsync<FiscalSaleConfirmation>("after-fiscal", token);
        }
    }

    private static async Task<T> WaitForKillAsync<T>(string boundary, CancellationToken token)
    {
        Console.WriteLine(CheckpointPrefix + boundary);
        Console.Out.Flush();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("The parent should have killed the cashier process.");
    }

}
