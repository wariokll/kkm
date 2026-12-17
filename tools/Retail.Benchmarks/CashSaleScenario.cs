using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Npgsql;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class CashSaleScenario
{
    private const int InterruptedExitCode = 73;

    public static async Task RunAsync(Uri address, string? reportDll = null)
    {
        using var limit = ScenarioBudget.Start(60);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var loyalty = new Loyalty.LoyaltyClient(admin);
        var accounts = new Accounts.AccountsClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var password = Guid.NewGuid().ToString("N");
        var buyer = new AddCounterpartyRequest
        {
            Id = NewId(), Name = "Bonus buyer " + suffix, SourceSystem = "cash_fixture", SourceId = NewId(), Customer = true
        };
        var cardCode = "LOYAL-" + suffix.ToUpperInvariant();
        var card = new EnrollBonusCardRequest { Id = NewId(), CustomerId = buyer.Id, Code = cardCode };
        var program = new BonusProgram { Id = NewId(), AccrualBasisPoints = 2500 };
        var first = await CreateEmployeeAsync("first", "cashier", "manager");
        var other = await CreateEmployeeAsync("other", "cashier");
        var approver = await CreateEmployeeAsync("manager", "manager");
        var warehouse = Reference("Cash test warehouse " + suffix);
        var product = Reference("Cash test bread " + suffix);
        product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        var type = Reference("Cash retail " + suffix);
        var vatCode = "CASH-" + suffix;
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        await commercial.AddPriceTypeAsync(type, cancellationToken: token);
        await commercial.AddVatRateAsync(new VatRate
        {
            Id = NewId(), Code = vatCode, Name = "Cash test VAT", SourceSystem = type.SourceSystem, SourceId = NewId(),
            Treatment = VatTreatment.Rate, RateBasisPoints = 1000, EffectiveFrom = "2000-01-01"
        }, cancellationToken: token);
        var promotion = new ProductPrice
        {
            Id = NewId(), ProductId = product.Id, PriceTypeId = type.Id, SourceSystem = type.SourceSystem, SourceId = NewId(),
            VatCode = vatCode, AmountKopecks = 500, IncludesVat = true, EffectiveFrom = "2000-01-01", DiscountBasisPoints = 5000
        };
        var cashierChannel = BenchmarkAccess.Authorized(channel, await BenchmarkAccess.LoginAsync(channel, address, other.Login, password, token));
        var forbidden = new Commercial.CommercialClient(cashierChannel);
        await ExpectRpcErrorAsync(forbidden.SetProductPriceAsync(promotion, cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);
        await commercial.SetProductPriceAsync(promotion, cancellationToken: token);
        Require((await commercial.SetProductPriceAsync(promotion, cancellationToken: token)).Duplicate, "discounted price replay");
        var conflict = promotion.Clone();
        conflict.DiscountBasisPoints++;
        await ExpectRpcErrorAsync(commercial.SetProductPriceAsync(conflict, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);
        conflict.DiscountBasisPoints = 10_001;
        await ExpectRpcErrorAsync(commercial.SetProductPriceAsync(conflict, cancellationToken: token).ResponseAsync,
            StatusCode.InvalidArgument);
        var storedPrice = await commercial.GetProductPriceAsync(new GetProductPriceRequest
        {
            ProductId = product.Id, PriceTypeId = type.Id, AsOf = "2000-01-01"
        }, cancellationToken: token);
        Require(storedPrice.Price.Equals(promotion), "commercial API returns the discount unchanged");
        await commercial.AddCounterpartyAsync(buyer, cancellationToken: token);
        var cashierLoyalty = new Loyalty.LoyaltyClient(cashierChannel);
        await ExpectRpcErrorAsync(cashierLoyalty.SetBonusProgramAsync(program, cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);
        await ExpectRpcErrorAsync(cashierLoyalty.EnrollBonusCardAsync(card, cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);
        await loyalty.SetBonusProgramAsync(program, cancellationToken: token);
        await loyalty.EnrollBonusCardAsync(card, cancellationToken: token);
        Require((await loyalty.EnrollBonusCardAsync(card, cancellationToken: token)).Duplicate, "card enrollment is idempotent");
        var differentCard = card.Clone();
        differentCard.Id = NewId();
        await ExpectRpcErrorAsync(loyalty.EnrollBonusCardAsync(differentCard, cancellationToken: token).ResponseAsync, StatusCode.AlreadyExists);
        await ReplenishAsync(4000);

        if (reportDll is not null)
        {
            await CheckWeightedReturnReportsAsync(reportDll);
            return;
        }

        var file = Path.GetTempFileName();
        var fiscalFile = Path.GetTempFileName();
        var terminalFile = Path.GetTempFileName();
        try
        {
            var cache = new StockCache(file);
            using var cashier = await SignInAsync(first);
            using var second = await SignInAsync(other);
            await cashier.SyncCatalogAsync(cache, token);
            var emulator = new CashFiscalEmulator(fiscalFile);
            var opener = new FiscalOperator(Guid.Parse(first.Id), first.Login);
            var otherOperator = new FiscalOperator(Guid.Parse(other.Id), other.Login);
            var draft = Basket(cache, cashier, 1000);
            var lookup = await cashier.FindBonusCardAsync(cache, cardCode.ToLowerInvariant(), token);
            Require(lookup is { FromCache: false } && lookup.Card.CustomerId == buyer.Id && lookup.Card.Program.Equals(program)
                && lookup.Card.BalanceKopecks == 0, "ordinary cashier finds the attached buyer and initial balance");
            draft.SetBonusCard(lookup!.Card);
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(draft, warehouse.Id, cashier.User, 249, emulator, token),
                CashPaymentError.InsufficientCash);
            await ExpectShiftErrorAsync(cache.SaveCashSaleAsync(draft, warehouse.Id, cashier.User, 500, emulator, token),
                FiscalShiftError.NoOpenShift);
            Require(cache.FindCashReceipt(draft.ReceiptId) is null && cache.ReadCashQueue(cashier.Origin, first.Id).Pending == 0,
                "rejected payments leave neither receipt nor queue item");
            cache.HoldBasket(draft, warehouse.Id, cashier.User);
            var held = cache.ListHeldBaskets(cashier.Origin, cashier.User).Single();
            var today = DateOnly.FromDateTime(DateTime.Today);
            Require(cache.ListHeldBaskets(second.Origin, second.User).Count == 0
                && cache.ListHeldBaskets("https://other.invalid", cashier.User).Count == 0,
                "held baskets are isolated by cashier and server");
            ExpectHeldError(() => cache.OpenHeldBasket(second.Origin, second.User, held.Id, held.Revision, today));
            ExpectHeldError(() => cache.CancelHeldBasket(second.Origin, second.User, held.Id, held.Revision));
            var staleDraft = cache.OpenHeldBasket(cashier.Origin, cashier.User, held.Id, held.Revision, today);
            draft = new StockCache(file).OpenHeldBasket(cashier.Origin, cashier.User, held.Id, held.Revision, today);
            Require(draft.BonusCard?.CardId == card.Id && draft.EstimatedBonusKopecks == 62,
                "held receipt preserves the card and the bonus estimate is rounded down");
            var nextProgram = new BonusProgram { Id = NewId(), AccrualBasisPoints = 1000 };
            await loyalty.SetBonusProgramAsync(nextProgram, cancellationToken: token);
            Require((await loyalty.SetBonusProgramAsync(program, cancellationToken: token)).Duplicate
                && (await ReadBonusCardAsync()).Program.Equals(nextProgram), "repeating an earlier program does not reactivate it");
            draft.SetQuantity(product.Id, 2000);
            draft.SetQuantity(product.Id, 1000);
            var cancelled = Basket(cache, cashier, 1000);
            cache.HoldBasket(cancelled, warehouse.Id, cashier.User);
            var cancelledEntry = cache.ListHeldBaskets(cashier.Origin, cashier.User).Single(item => item.Id == cancelled.ReceiptId);
            cache.CancelHeldBasket(cashier.Origin, cashier.User, cancelledEntry.Id, cancelledEntry.Revision);
            cache.CancelHeldBasket(cashier.Origin, cashier.User, cancelledEntry.Id, cancelledEntry.Revision);
            ExpectHeldError(() => cache.HoldBasket(cancelled, warehouse.Id, cashier.User));
            await ExpectShiftErrorAsync(emulator.ReadLastZReportAsync(token), FiscalShiftError.NoClosedShift);
            var openId = Guid.CreateVersion7();
            var opened = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => emulator.OpenShiftAsync(openId, opener, token)));
            var shift = opened[0];
            Require(opened.All(item => item == shift) && shift.Number == 1, "concurrent opens return the original shift");
            await ExpectShiftErrorAsync(emulator.OpenShiftAsync(Guid.CreateVersion7(), otherOperator, token), FiscalShiftError.AlreadyOpen);
            await ExpectShiftErrorAsync(emulator.OpenShiftAsync(openId, otherOperator, token), FiscalShiftError.OperationConflict);
            var emptyX = await emulator.ReadXReportAsync(shift.Id, opener, token);
            Require(emptyX.SaleCount == 0 && emptyX.Drawer.BalanceKopecks == 0 && !emptyX.IsClosing
                && await emulator.GetOpenShiftAsync(token) == shift,
                "X report on an empty shift leaves it open");
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(cancelled, warehouse.Id, cashier.User, 500, emulator, token),
                CashPaymentError.HeldBasketChanged);
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(staleDraft, warehouse.Id, cashier.User, 500, emulator, token),
                CashPaymentError.HeldBasketChanged);
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(draft, NewId(), cashier.User, 500, emulator, token),
                CashPaymentError.InvalidContext);
            Require(cache.ReadCashQueue(cashier.Origin, first.Id).Pending == 0 && await BalanceAsync() == 4000,
                "holding, cancelling and rejected payment leave balances and queues intact");
            await ExpectShiftErrorAsync(emulator.MoveCashAsync(Guid.CreateVersion7(), shift.Id, opener,
                FiscalCashMovementKind.Deposit, 0, token), FiscalShiftError.InvalidCashMovement);
            await ExpectShiftErrorAsync(emulator.MoveCashAsync(Guid.CreateVersion7(), shift.Id, opener,
                FiscalCashMovementKind.Withdrawal, 1, token), FiscalShiftError.InsufficientDrawerCash);
            Require(await emulator.ReadLastCashMovementAsync(token) is null, "rejected cash movements leave the journal empty");
            var depositId = Guid.CreateVersion7();
            var paidIn = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => emulator.MoveCashAsync(depositId, shift.Id, opener, FiscalCashMovementKind.Deposit, 1000, token)));
            var deposit = paidIn[0];
            Require(paidIn.All(movement => movement == deposit) && deposit.Operator == opener
                && deposit.BalanceKopecks == 1000, "concurrent deposit retries produce one movement");
            await ExpectShiftErrorAsync(emulator.MoveCashAsync(depositId, shift.Id, opener, FiscalCashMovementKind.Deposit, 1100, token),
                FiscalShiftError.OperationConflict);
            var paid = await cache.SaveCashSaleAsync(draft, warehouse.Id, cashier.User, 500, emulator, token);
            var duplicate = await cache.SaveCashSaleAsync(draft, warehouse.Id, cashier.User, 500, emulator, token);
            Require(paid.Id == draft.ReceiptId && duplicate.CreatedAt == paid.CreatedAt && paid.ChangeKopecks == 250
                && paid.Lines.Single().QuantityMilli == 1000 && paid.ShiftId == shift.Id, "paid receipt, shift, change and repeated saving");
            Require(cache.ListHeldBaskets(cashier.Origin, cashier.User).Count == 0
                && cache.FindCashReceipt(held.Id)?.Id == paid.Id, "payment consumes the held draft and keeps the receipt UUID");
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(draft, warehouse.Id, cashier.User, 600, emulator, token),
                CashPaymentError.ReceiptConflict);
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(draft, warehouse.Id, second.User, 500, emulator, token),
                CashPaymentError.InvalidContext);
            await ExpectShiftErrorAsync(cache.CloseCashShiftAsync(shift.Id, otherOperator, emulator, token),
                FiscalShiftError.PendingReceipts);

            var reopened = new StockCache(file);
            var recovered = reopened.FindCashReceipt(paid.Id);
            Require(recovered is not null && recovered.Lines.SequenceEqual(paid.Lines) && recovered.CashierId == first.Id
                && recovered.RegisterId == paid.RegisterId && reopened.ReadCashQueue(cashier.Origin, first.Id).Pending == 1,
                "receipt and queue survive reopening SQLite");
            await second.FlushCashSalesAsync(reopened, token);
            Require(await BalanceAsync() == 4000 && reopened.ReadCashQueue(cashier.Origin, first.Id).Pending == 1,
                "a different cashier cannot drain the owner's queue");

            await reopened.FiscalizePendingCashSalesAsync(second.Origin, second.User.Id, emulator, token);
            Require(reopened.ReadCashQueue(cashier.Origin, first.Id).AwaitingFiscalization == 1
                && reopened.FindFiscalConfirmation(paid.Id) is null, "another cashier cannot issue the device document");
            await cashier.FlushCashSalesAsync(reopened, token);
            Require(await BalanceAsync() == 4000, "the server queue waits for device confirmation");

            var outage = new InterruptedFiscalDevice(emulator, issueBeforeFailure: false);
            await ExpectFiscalFailureAsync<IOException>(reopened.FiscalizePendingCashSalesAsync(cashier.Origin, first.Id, outage, token));
            Require(outage.Issued is null && reopened.FindFiscalConfirmation(paid.Id) is null
                && reopened.FindCashReceipt(paid.Id) is not null, "a failure before issue keeps the paid receipt for recovery");
            await InterruptAfterDeviceCommitAsync(file, fiscalFile, paid.Id, token);
            var lostReply = new InterruptedFiscalDevice(emulator, issueBeforeFailure: true);
            await ExpectFiscalFailureAsync<IOException>(reopened.FiscalizePendingCashSalesAsync(cashier.Origin, first.Id, lostReply, token));
            var issued = lostReply.Issued;
            Require(issued is not null && reopened.FindFiscalConfirmation(paid.Id) is null,
                "device committed while the cash application has no confirmation");
            await cashier.FlushCashSalesAsync(reopened, token);
            Require(await BalanceAsync() == 4000, "an ambiguous device outcome still blocks server posting");

            emulator = new CashFiscalEmulator(fiscalFile);
            var recoveredCache = new StockCache(file);
            await Task.WhenAll(recoveredCache.FiscalizePendingCashSalesAsync(cashier.Origin, first.Id, emulator, token),
                reopened.FiscalizePendingCashSalesAsync(cashier.Origin, first.Id, emulator, token));
            Require(recoveredCache.FindFiscalConfirmation(paid.Id) == issued
                && issued?.ShiftId == shift.Id && recoveredCache.ReadCashQueue(cashier.Origin, first.Id).AwaitingFiscalization == 0
                && await emulator.GetOpenShiftAsync(token) == shift,
                "recovery of the original device number and timestamp");
            await ExpectFiscalFailureAsync<InvalidDataException>(emulator.FiscalizeSaleAsync(paid with { ChangeKopecks = 0 }, token));
            var oneSaleX = await emulator.ReadXReportAsync(shift.Id, opener, token);
            Require(oneSaleX.SaleCount == 1 && oneSaleX.TotalKopecks == 250 && oneSaleX.VatKopecks == 23
                && oneSaleX.Drawer.DepositedKopecks == 1000 && oneSaleX.Drawer.BalanceKopecks == 1250
                && !oneSaleX.IsClosing && await emulator.GetOpenShiftAsync(token) == shift,
                "X includes the recovered sale once and leaves the shift open");
            var withdrawal = await emulator.MoveCashAsync(Guid.CreateVersion7(), shift.Id, otherOperator,
                FiscalCashMovementKind.Withdrawal, 400, token);
            Require(withdrawal.Operator == otherOperator && withdrawal.BalanceKopecks == 850,
                "withdrawal records its operator and uses sales net of change");
            var concurrent = await Task.WhenAll(TryWithdrawAsync(emulator, shift.Id, opener, 500),
                TryWithdrawAsync(emulator, shift.Id, otherOperator, 500));
            var winner = concurrent.Single(movement => movement is not null);
            var cashX = await emulator.ReadXReportAsync(shift.Id, opener, token);
            Require(winner?.BalanceKopecks == 350 && await emulator.ReadLastCashMovementAsync(token) == winner
                && cashX.Drawer == new FiscalCashTotals(0, 1000, 900, 350) && cashX.SaleCount == 1 && cashX.TotalKopecks == 250,
                "concurrent withdrawals cannot overdraw and cash movements do not change sales totals");

            var wrongDatabase = paid.ToSaleRequest();
            wrongDatabase.CacheEpoch = Guid.NewGuid().ToString();
            await ExpectRpcErrorAsync(cashier.SubmitSaleAsync(wrongDatabase, token), StatusCode.FailedPrecondition);
            Require(await BalanceAsync() == 4000, "a different database epoch cannot post the receipt");
            var discountedSale = paid.ToSaleRequest();
            Require(discountedSale.Pricing?.Lines.Single().DiscountKopecks == 250
                && discountedSale.Pricing.Lines.Single().TotalKopecks == 250, "the offline queue carries the discounted receipt");
            var packet = discountedSale.ToByteArray();
            await ExpectRpcErrorAsync(stock.SubmitRegisterSaleAsync(discountedSale,
                new Metadata { { "retail-receipt-sha256-bin", new byte[32] } }, cancellationToken: token).ResponseAsync, StatusCode.DataLoss);
            using (var fixture = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
            {
                fixture.Open();
                using var change = fixture.CreateCommand();
                change.CommandText = "UPDATE cash_sale SET event = $event WHERE receipt_id = $receipt;";
                change.Parameters.AddWithValue("$receipt", paid.Id.ToString());
                change.Parameters.AddWithValue("$event", new byte[] { 0xff });
                change.ExecuteNonQuery();
                await cashier.FlushCashSalesAsync(reopened, token);
                Require(reopened.ReadCashQueue(cashier.Origin, first.Id) is { Pending: 1, Rejection: StatusCode.DataLoss }
                    && await BalanceAsync() == 4000, "an altered local packet never reaches the server and remains pending");
                change.Parameters["$event"].Value = packet;
                change.ExecuteNonQuery();
            }
            var forged = discountedSale.Clone();
            forged.Pricing.Lines[0].DiscountKopecks++;
            await ExpectRpcErrorAsync(cashier.SubmitSaleAsync(forged, token), StatusCode.FailedPrecondition);
            forged = discountedSale.Clone();
            forged.Pricing.Lines[0].VatRateBasisPoints = 0;
            await ExpectRpcErrorAsync(cashier.SubmitSaleAsync(forged, token), StatusCode.FailedPrecondition);
            forged = discountedSale.Clone();
            forged.BonusCard.CardId = NewId();
            await ExpectRpcErrorAsync(cashier.SubmitSaleAsync(forged, token), StatusCode.FailedPrecondition);
            Require(await BalanceAsync() == 4000 && (await ReadBonusCardAsync()).BalanceKopecks == 0,
                "incorrect price, VAT or card leave stock and bonuses intact");
            var original = await cashier.SubmitSaleAsync(discountedSale, token);
            Require(!original.Duplicate && original.HasBonusDeltaKopecks && original.BonusDeltaKopecks == 62
                && (await ReadBonusCardAsync()).BalanceKopecks == 62 && await BalanceAsync() == 3000
                && reopened.ReadCashQueue(cashier.Origin, first.Id).Pending == 1,
                "stock and captured program accrue together before the simulated loss of acknowledgement");
            await cashier.SignOutAsync(token);
            await ExpectRpcErrorAsync(cashier.FlushCashSalesAsync(reopened, token), StatusCode.Unauthenticated);
            Require(reopened.ReadCashQueue(cashier.Origin, first.Id).Pending == 1, "an expired session retains the pending receipt");
            using var resumed = await SignInAsync(first);
            await Task.WhenAll(resumed.FlushCashSalesAsync(reopened, token), resumed.FlushCashSalesAsync(cache, token));
            Require(await BalanceAsync() == 3000 && reopened.ReadCashQueue(resumed.Origin, first.Id).Pending == 0,
                "same operator acknowledges committed sale exactly once");
            var replay = await resumed.SubmitSaleAsync(paid.ToSaleRequest(), token);
            Require(replay.Duplicate && replay.JournalSequence == original.JournalSequence && replay.BonusDeltaKopecks == 62
                && reopened.FindCashBonusDelta(paid.Id) == 62 && (await ReadBonusCardAsync()).BalanceKopecks == 62,
                "replay returns the original bonus and journal position without re-accruing");

            var tooMuch = await reopened.SaveCashSaleAsync(Basket(reopened, resumed, 5000), warehouse.Id, resumed.User, 1500, emulator, token);
            var next = await reopened.SaveCashSaleAsync(Basket(reopened, resumed, 1000), warehouse.Id, resumed.User, 250, emulator, token);
            Require(tooMuch.RegisterId == paid.RegisterId && next.RegisterId == paid.RegisterId, "stable register ID");
            await reopened.FiscalizePendingCashSalesAsync(resumed.Origin, first.Id, emulator, token);
            Require(reopened.FindFiscalConfirmation(tooMuch.Id)?.DocumentNumber == issued!.DocumentNumber + 1
                && reopened.FindFiscalConfirmation(next.Id)?.DocumentNumber == issued.DocumentNumber + 2,
                "only one device document was created for each receipt");
            await resumed.FlushCashSalesAsync(reopened, token);
            var blocked = reopened.ReadCashQueue(resumed.Origin, first.Id);
            Require(blocked.Pending == 2 && blocked.BlockedReceipt == tooMuch.Id
                && blocked.Rejection == StatusCode.FailedPrecondition && await BalanceAsync() == 3000,
                "stock shortage keeps both receipts in FIFO order");
            var close = await reopened.CloseCashShiftAsync(shift.Id, otherOperator, emulator, token);
            Require(close.IsClosing && close.Operator == otherOperator && close.SaleCount == 3 && close.TotalKopecks == 1750
                && close.VatKopecks == 160 && close.Drawer == new FiscalCashTotals(0, 1000, 900, 1850)
                && await emulator.GetOpenShiftAsync(token) is null,
                "Z freezes device totals and records the closing cashier despite unsent stock events");
            var restartedDevice = new CashFiscalEmulator(fiscalFile);
            Require(await restartedDevice.ReadLastZReportAsync(token) == close
                && await reopened.CloseCashShiftAsync(shift.Id, otherOperator, restartedDevice, token) == close,
                "Z persists across restart and repeated closing");
            Require(await restartedDevice.ReadLastCashMovementAsync(token) == winner
                && await restartedDevice.MoveCashAsync(depositId, shift.Id, opener, FiscalCashMovementKind.Deposit, 1000, token) == deposit,
                "cash movement journal and original receipt of deposit survive restart and closing");
            await ExpectShiftErrorAsync(restartedDevice.MoveCashAsync(Guid.CreateVersion7(), shift.Id, opener,
                FiscalCashMovementKind.Deposit, 100, token), FiscalShiftError.NoOpenShift);
            await ExpectShiftErrorAsync(reopened.SaveCashSaleAsync(Basket(reopened, resumed, 1000), warehouse.Id,
                resumed.User, 250, restartedDevice, token), FiscalShiftError.NoOpenShift);
            var secondShift = await restartedDevice.OpenShiftAsync(Guid.CreateVersion7(), otherOperator, token);
            var nextX = await restartedDevice.ReadXReportAsync(secondShift.Id, otherOperator, token);
            Require(secondShift.Number == shift.Number + 1 && secondShift.OpeningCashKopecks == 1850 && nextX.SaleCount == 0
                && nextX.Drawer == new FiscalCashTotals(1850, 0, 0, 1850), "the next shift carries over cash with zero sale and movement totals");
            await ExpectShiftErrorAsync(restartedDevice.MoveCashAsync(Guid.CreateVersion7(), shift.Id, opener,
                FiscalCashMovementKind.Deposit, 100, token), FiscalShiftError.DifferentShift);
            Require(await restartedDevice.FiscalizeSaleAsync(paid, token) == issued
                && await restartedDevice.OpenShiftAsync(openId, opener, token) == shift
                && await restartedDevice.GetOpenShiftAsync(token) == secondShift, "replays do not change the active shift");
            await ExpectShiftErrorAsync(restartedDevice.FiscalizeSaleAsync(paid with { Id = Guid.CreateVersion7() }, token),
                FiscalShiftError.DifferentShift);
            await ReplenishAsync(3000);
            await resumed.FlushCashSalesAsync(reopened, token);
            var sentFirst = await resumed.SubmitSaleAsync(tooMuch.ToSaleRequest(), token);
            var sentSecond = await resumed.SubmitSaleAsync(next.ToSaleRequest(), token);
            Require(sentFirst.Duplicate && sentSecond.Duplicate && sentFirst.JournalSequence < sentSecond.JournalSequence,
                "recovery posts the two queued receipts in order");
            await resumed.SyncAsync(reopened, warehouse.Id, token);
            Require(reopened.ReadCashQueue(resumed.Origin, first.Id).Pending == 0
                && reopened.Find(resumed.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 0,
                "empty queue and final balance in the register cache");

            await ReplenishAsync(1000);
            var otherPaid = await reopened.SaveCashSaleAsync(Basket(reopened, second, 1000), warehouse.Id,
                second.User, 250, restartedDevice, token);
            await reopened.FiscalizePendingCashSalesAsync(second.Origin, second.User.Id, restartedDevice, token);
            await second.FlushCashSalesAsync(reopened, token);
            await CheckCashReturnsAsync(reopened, paid, second, resumed, restartedDevice, secondShift, otherOperator);
            await restartedDevice.MoveCashAsync(Guid.CreateVersion7(), secondShift.Id, otherOperator,
                FiscalCashMovementKind.Withdrawal, 1850, token);
            var secondZ = await reopened.CloseCashShiftAsync(secondShift.Id, otherOperator, restartedDevice, token);
            Require(otherPaid.ShiftId == secondShift.Id && secondZ.SaleCount == 1 && secondZ.TotalKopecks == 250
                && secondZ.VatKopecks == 23 && await restartedDevice.ReadLastZReportAsync(token) == secondZ
                && secondZ.Drawer == new FiscalCashTotals(1850, 0, 1850, 0) && secondZ.Returns == new FiscalReturnTotals(3, 250, 23)
                && await reopened.CloseCashShiftAsync(shift.Id, opener, restartedDevice, token) == close,
                "second cashier closes an independent shift and the first Z report stays frozen");
            await CheckBonusPaymentsAsync(reopened, resumed, second, restartedDevice, opener);
            await CheckCardPaymentsAsync(reopened, resumed, second, restartedDevice, opener);
            await CheckReceiptQueueIsolationAsync(reopened, resumed, second, restartedDevice, opener);
        }
        finally
        {
            File.Delete(file);
            File.Delete(fiscalFile);
            File.Delete(terminalFile);
        }

        Console.WriteLine("Cash refund checks passed: four invalid amounts denied before fiscalization; legacy unpriced refused; partials 83+84+83, reordered posting, replay, VAT, discount and bonus. ");
        Console.WriteLine("Cash sales passed: bonus reservations, mixed payments, refunds, discounts, fiscal recovery, stock replay and X/Z totals.");
        Console.WriteLine($"Cash fixture: {warehouse.Name} | {type.Name} | {product.Barcode}");
        Console.WriteLine($"Bonus fixture: {cardCode} | {buyer.Name}");

        async Task<User> CreateEmployeeAsync(string label, params string[] roles) => await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = $"cash-{label}-{suffix}", Password = password, Roles = { roles }
        }, cancellationToken: token);

        Task<RegisterSession> SignInAsync(User user) => RegisterSession.SignInAsync(address.AbsoluteUri, user.Login, password, token);

        SaleBasket Basket(StockCache cache, RegisterSession session, long quantity)
        {
            var basket = new SaleBasket(cache, session.Origin, type.Id, DateOnly.FromDateTime(DateTime.Today));
            basket.AddBarcode(product.Barcode, quantity);
            return basket;
        }

        async Task ReplenishAsync(long amount) => await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = amount } }
        }, cancellationToken: token);

        async Task<long> BalanceAsync() => (await stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product.Id
        }, cancellationToken: token)).QuantityMilli;

        Task<BonusCard> ReadBonusCardAsync() =>
            loyalty.GetBonusCardAsync(new GetBonusCardRequest { Code = cardCode }, cancellationToken: token).ResponseAsync;

        async Task CheckWeightedReturnReportsAsync(string executable)
        {
            Require(address.IsLoopback && Environment.GetEnvironmentVariable("RETAIL_CASH_REPORT_LAB") == "disposable-loopback"
                && File.Exists(executable) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RetailReports__Connection")),
                "the report scenario requires an isolated disposable server and a report reader");
            var firstDate = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var productA = Reference("Weighted return A " + suffix);
            var productB = Reference("Weighted return B " + suffix);
            var quoteA = await AddWeightedAsync(productA, 25);
            var quoteB = await AddWeightedAsync(productB, 35);
            await stock.PostReceiptAsync(new()
            {
                DocumentId = NewId(), WarehouseId = warehouse.Id,
                Lines = { new ReceiptLine { ProductId = productA.Id, QuantityMilli = 1000, UnitCostKopecks = 4 },
                    new ReceiptLine { ProductId = productB.Id, QuantityMilli = 1000, UnitCostKopecks = 6 } }
            }, cancellationToken: token);
            var snapshot = await stock.SyncStockAsync(new() { WarehouseId = warehouse.Id }, cancellationToken: token);
            var register = NewId();
            using var cashier = await SignInAsync(other);
            using var manager = await SignInAsync(approver);
            var pay = new SubmitRegisterSaleRequest
            {
                ReceiptId = NewId(), RegisterId = register, WarehouseId = warehouse.Id, CacheEpoch = snapshot.CacheEpoch,
                CustomerId = buyer.Id, Pricing = new RegisterSalePricing { PriceTypeId = type.Id },
                BonusCard = new RegisterBonusCard { CardId = card.Id, ProgramId = program.Id },
                Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 200 } }
            };
            pay.Pricing.Lines.Add(new RegisterSaleLinePricing { ProductId = product.Id, PriceId = promotion.Id,
                VatRateBasisPoints = 1000, TotalKopecks = 50, DiscountKopecks = 50, VatKopecks = 5 });
            Require((await cashier.SubmitSaleAsync(pay, token)).BonusDeltaKopecks == 12, "seed 12 bonus kopecks");
            var sale = pay.Clone();
            sale.ReceiptId = NewId();
            sale.Lines.Clear();
            sale.Lines.AddRange([new SaleLine { ProductId = productA.Id, QuantityMilli = 1000 },
                new SaleLine { ProductId = productB.Id, QuantityMilli = 1000 }]);
            sale.Pricing.Lines.Clear();
            sale.Pricing.Lines.AddRange([new RegisterSaleLinePricing { ProductId = productA.Id, PriceId = quoteA,
                VatRateBasisPoints = 1000, TotalKopecks = 20, DiscountKopecks = 5, VatKopecks = 2 },
                new RegisterSaleLinePricing { ProductId = productB.Id, PriceId = quoteB,
                VatRateBasisPoints = 1000, TotalKopecks = 28, DiscountKopecks = 7, VatKopecks = 3 }]);
            sale.BonusCard.PaymentKopecks = 2;
            sale.BonusCard.ReservationId = NewId();
            await new Loyalty.LoyaltyClient(cashierChannel).ReserveBonusPaymentAsync(sale, cancellationToken: token);
            Require((await cashier.SubmitSaleAsync(sale, token)).BonusDeltaKopecks == 9
                && (await ReadBonusCardAsync()).BalanceKopecks == 21, "weighted mixed sale: 46 cash, two bonuses paid and 11 earned");

            var head = await ApproveAsync(vat: 3, discount: 7, bonus: 2);
            var tail = await ApproveAsync(vat: 2, discount: 5, bonus: 0);
            Require((await cashier.SubmitReturnAsync(tail, token)).BonusDeltaKopecks == -5
                && (await ReadBonusCardAsync()).BalanceKopecks == 16,
                "later half delivered first restores zero bonus and removes five accrual kopecks");
            Require((await cashier.SubmitReturnAsync(tail, token)).Duplicate && (await ReadBonusCardAsync()).BalanceKopecks == 16,
                "reordered replay does not restore bonus twice");
            await CheckPartsAsync(tail, (500L, 10L, 1L, 2L, 0L), (500L, 14L, 1L, 3L, 0L));
            await CheckReportAsync(0.09m, 0.13m, 0.02m, 0.03m, (tail, -0.24m, 0m, -0.02m));
            Require((await cashier.SubmitReturnAsync(head, token)).BonusDeltaKopecks == -4
                && (await ReadBonusCardAsync()).BalanceKopecks == 12, "full return restores spent bonuses and removes accrued bonuses exactly");
            await CheckPartsAsync(head, (0L, 10L, 1L, 3L, 1L), (0L, 14L, 2L, 4L, 1L));
            await CheckReportAsync(0m, 0m, 0m, 0m, (head, -0.24m, -0.02m, -0.03m));
            var reversal = new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = tail.ReceiptId };
            await stock.ReverseDocumentAsync(reversal, cancellationToken: token);
            Require((await ReadBonusCardAsync()).BalanceKopecks == 18, "reversal retains the earliest half's exact bonus");
            Require((await stock.ReverseDocumentAsync(reversal, cancellationToken: token)).Duplicate
                && (await ReadBonusCardAsync()).BalanceKopecks == 18, "reversal replay leaves the bonus balance unchanged");
            await CheckPartsAsync(tail, (500L, 10L, 1L, 2L, 0L), (500L, 14L, 1L, 3L, 0L));
            await CheckReportAsync(0.10m, 0.14m, 0.02m, 0.03m,
                (new SubmitRegisterReturnRequest { ReceiptId = reversal.DocumentId }, 0.24m, 0m, 0.02m));
            Console.WriteLine("Weighted cash refund report passed: out-of-order two-line refunds, exact line profit, receipt VAT, bonus balance, replay and reversal.");

            async Task<string> AddWeightedAsync(AddReferenceRequest item, long shelf)
            {
                await stock.AddProductAsync(item, cancellationToken: token);
                var price = promotion.Clone();
                price.Id = NewId();
                price.SourceId = NewId();
                price.ProductId = item.Id;
                price.AmountKopecks = shelf;
                price.DiscountBasisPoints = 2000;
                await commercial.SetProductPriceAsync(price, cancellationToken: token);
                return price.Id;
            }

            async Task<SubmitRegisterReturnRequest> ApproveAsync(long vat, long discount, long bonus)
            {
                var body = new SubmitRegisterReturnRequest
                {
                    ReceiptId = NewId(), RegisterId = register, OriginalReceiptId = sale.ReceiptId, CacheEpoch = snapshot.CacheEpoch,
                    Lines = { new SaleLine { ProductId = productA.Id, QuantityMilli = 500 },
                        new SaleLine { ProductId = productB.Id, QuantityMilli = 500 } },
                    TotalKopecks = 24, VatKopecks = vat, DiscountKopecks = discount
                };
                if (bonus != 0) body.BonusPaymentKopecks = bonus;
                var approved = await manager.ApproveReturnAsync(new() { CashierId = cashier.User.Id, Receipt = body }, token);
                body.ApprovalId = approved.Id;
                return body;
            }

            async Task CheckPartsAsync(SubmitRegisterReturnRequest receipt, (long, long, long, long, long) lineA,
                (long, long, long, long, long) lineB)
            {
                await using var database = new NpgsqlConnection(Environment.GetEnvironmentVariable("RetailReports__Connection"));
                await database.OpenAsync(token);
                await using var transaction = await database.BeginTransactionAsync(token);
                await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", database, transaction))
                    await readOnly.ExecuteNonQueryAsync(token);
                await using var query = new NpgsqlCommand("""
                    SELECT p.product_id, p.before_milli, p.total_kopecks, p.vat_kopecks, p.discount_kopecks, p.bonus_kopecks
                    FROM inventory_register_cash_return_part p JOIN inventory_register_return r ON r.receipt_id=p.receipt_id
                    WHERE p.receipt_id=$1 AND p.posted AND r.cash_parts_recorded;
                    """, database, transaction);
                query.Parameters.Add(new NpgsqlParameter { Value = Guid.Parse(receipt.ReceiptId) });
                var byProduct = new Dictionary<string, (long, long, long, long, long)>();
                await using var rows = await query.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token))
                    byProduct.Add(rows.GetGuid(0).ToString(), (rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5)));
                Require(byProduct.Count == 2 && byProduct[productA.Id] == lineA && byProduct[productB.Id] == lineB,
                    "total, VAT, discount and bonus are persisted for each product's original weighted interval");
            }

            async Task CheckReportAsync(decimal revenueA, decimal revenueB, decimal costA, decimal costB,
                (SubmitRegisterReturnRequest Receipt, decimal Gross, decimal Bonus, decimal Vat) check)
            {
                var output = Directory.CreateTempSubdirectory("retail-weighted-report-");
                try
                {
                    var path = Path.Combine(output.FullName, "report");
                    var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false };
                    var date = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    foreach (var arg in new[] { executable, "report", firstDate, date, path }) start.ArgumentList.Add(arg);
                    using var report = Process.Start(start) ?? throw new InvalidOperationException("Could not start the report.");
                    try { await report.WaitForExitAsync(token); }
                    finally { if (!report.HasExited) report.Kill(); }
                    Require(report.ExitCode is 0 or 3, "back-office report exported");
                    var csv = File.ReadAllLines(Path.Combine(path, "По товарам.csv"));
                    AssertProduct(productA.Id, revenueA, costA);
                    AssertProduct(productB.Id, revenueB, costB);
                    var auditRow = File.ReadAllLines(Path.Combine(path, "Кассовые операции.csv")).Skip(1)
                        .Select(line => line.Split(';')).Single(row => row[0] == '"' + check.Receipt.ReceiptId + '"');
                    Require(Money(auditRow[6]) == check.Gross && Money(auditRow[8]) == check.Bonus && Money(auditRow[10]) == check.Vat,
                        "check history shows the exact tender and VAT with correct reversal sign");

                    void AssertProduct(string item, decimal revenue, decimal cost)
                    {
                        var row = csv.Skip(1).Select(line => line.Split(';')).Single(row => row[1] == '"' + item + '"');
                        Require(Money(row[4]) == revenue && Money(row[5]) == cost && Money(row[6]) == revenue - cost && row[7] == "0",
                            "weighted per-product revenue, cost and profit use the posted amount, not the timestamp order");
                    }
                }
                finally
                {
                    output.Delete(recursive: true);
                }
            }

            static decimal Money(string field) => decimal.Parse(field.Replace(',', '.'), CultureInfo.InvariantCulture);
        }

        async Task CheckReceiptQueueIsolationAsync(StockCache cache, RegisterSession firstCashier, RegisterSession secondCashier,
            IFiscalShiftDevice device, FiscalOperator actor)
        {
            using var author = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, firstCashier.User.Login, password, cache, token);
            using var active = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, secondCashier.User.Login, password, cache, token);
            var shift = await device.OpenShiftAsync(Guid.CreateVersion7(), actor, token);
            var rejected = await author.SaveCashSaleAsync(cache, Basket(cache, author, 2000), warehouse.Id, 500, device, token);
            await active.SaveCashSaleAsync(cache, Basket(cache, active, 200), warehouse.Id, 50, device, token);
            await active.FiscalizeCashSalesAsync(cache, device, token);
            await active.FlushCashSalesAsync(cache, token);
            var blocked = cache.ReadCashQueue(author.Origin, author.User.Id);
            Require(blocked is { Pending: 1, Rejection: StatusCode.FailedPrecondition } && blocked.BlockedReceipt == rejected.Id
                && cache.CountOtherRejectedCashSales(active.Origin, active.User.Id) == 1
                && cache.ReadCashQueue(active.Origin, active.User.Id).Pending == 0 && await BalanceAsync() == 800,
                "one cashier's rejected receipt stays queued while the next cashier's sale is posted");

            await ReplenishAsync(1200);
            await active.FlushCashSalesAsync(cache, token);
            var replay = await author.SubmitSaleAsync(rejected.ToSaleRequest(), token);
            Require(replay.Duplicate && cache.ReadCashQueue(author.Origin, author.User.Id).Pending == 0
                && cache.CountOtherRejectedCashSales(active.Origin, active.User.Id) == 0 && await BalanceAsync() == 0,
                "replenishment allows the original rejected receipt to post once without its cashier's login");
            await cache.CloseCashShiftAsync(shift.Id, actor, device, token);
            await ReplenishAsync(1000);
            Console.WriteLine("Receipt queue isolation passed: rejection does not block the next cashier, replenishment posts the original.");
        }

        async Task CheckCardPaymentsAsync(StockCache cache, RegisterSession cashier, RegisterSession otherCashier,
            IFiscalShiftDevice device, FiscalOperator actor)
        {
            using var author = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, password, cache, token);
            using var relay = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, otherCashier.User.Login, password, cache, token);
            var terminal = new CardTerminalEmulator(terminalFile);
            var draft = Basket(cache, cashier, 400);
            await ExpectShiftErrorAsync(cache.PayByCardAsync(draft, warehouse.Id, cashier.User, device, terminal, token),
                FiscalShiftError.NoOpenShift);
            var shift = await device.OpenShiftAsync(Guid.CreateVersion7(), actor, token);
            var decline = new CardTerminalEmulator(terminalFile, declinePayments: true);
            var declined = await cache.PayByCardAsync(draft, warehouse.Id, cashier.User, device, decline, token);
            Require(declined is { Status: CardPaymentStatus.Declined, Receipt: null }
                && cache.FindPendingCardSale(cashier.Origin, cashier.User.Id) is null && cache.FindCashReceipt(draft.ReceiptId) is null,
                "decline leaves the basket available and creates no sale");

            var beforeCharge = new InterruptedTerminal(terminal, commitPayment: false);
            await ExpectFiscalFailureAsync<IOException>(cache.PayByCardAsync(draft, warehouse.Id, cashier.User, device, beforeCharge, token, author));
            await ExpectShiftErrorAsync(cache.CloseCashShiftAsync(shift.Id, actor, device, token), FiscalShiftError.PendingReceipts);
            await relay.ReconcilePreviousCardPaymentsAsync(cache, terminal, token);
            Require(await cache.RecoverCardSaleAsync(cashier.Origin, cashier.User.Id, terminal, cancel: false, token) is null
                && cache.FindPendingCardSale(otherCashier.Origin, otherCashier.User.Id) is null,
                "checking an unanswered operation or switching cashier does not start a debit");
            var cancelled = await cache.RecoverCardSaleAsync(cashier.Origin, cashier.User.Id, terminal, cancel: true, token);
            Require(cancelled is { Status: CardPaymentStatus.Cancelled, Receipt: null }
                && (await terminal.PayAsync(beforeCharge.Request!, token)).Status == CardPaymentStatus.Cancelled,
                "cancellation prevents a delayed payment with the old terminal ID");

            cache.HoldBasket(draft, warehouse.Id, cashier.User);
            var held = cache.ListHeldBaskets(cashier.Origin, cashier.User).Single();
            var afterCharge = new InterruptedTerminal(terminal, commitPayment: true);
            await ExpectFiscalFailureAsync<IOException>(cache.PayByCardAsync(draft, warehouse.Id, cashier.User, device, afterCharge, token, author));
            await ExpectCashErrorAsync(cache.SaveCashSaleAsync(draft, warehouse.Id, cashier.User, 100, device, token),
                CashPaymentError.CardPaymentPending);
            ExpectHeldError(() => cache.CancelHeldBasket(cashier.Origin, cashier.User, held.Id, held.Revision));
            Require(cache.FindCashReceipt(draft.ReceiptId) is null && await BalanceAsync() == 1000
                && cache.FindPendingCardSale(cashier.Origin, cashier.User.Id)?.TerminalOperationId == afterCharge.Request!.OperationId,
                "a lost terminal response leaves a durable operation without moving stock");

            cache = new StockCache(file);
            terminal = new CardTerminalEmulator(terminalFile);
            var recovered = await cache.RecoverCardSaleAsync(cashier.Origin, cashier.User.Id, terminal, cancel: true, token);
            Require(recovered is { Status: CardPaymentStatus.Approved, Receipt: not null },
                "recovery discovers approval even if cashier requests cancellation after the debit");
            var paid = recovered!.Receipt!;
            var retry = await cache.PayByCardAsync(draft, warehouse.Id, cashier.User, device, terminal, token);
            Require(paid.Id == draft.ReceiptId && paid.CardTotalKopecks == 100 && paid.VatKopecks == 9
                && paid.CashTotalKopecks == 0 && retry.Receipt?.TerminalOperationId == paid.TerminalOperationId
                && cache.ListHeldBaskets(cashier.Origin, cashier.User).Count == 0,
                "original attempt settles once and consumes the held basket");
            await ExpectFiscalFailureAsync<InvalidDataException>(terminal.PayAsync(afterCharge.Request! with { AmountKopecks = 101 }, token));
            await relay.FiscalizeCashSalesAsync(cache, device, token);
            Require(cache.FindFiscalConfirmation(paid.Id) is not null,
                "second cashier can complete fiscalization of the original signed card sale");
            var request = paid.ToSaleRequest();
            var wrongAmount = request.Clone();
            wrongAmount.CardPayment.AmountKopecks++;
            await ExpectRpcErrorAsync(cashier.SubmitSaleAsync(wrongAmount, token), StatusCode.InvalidArgument);
            Require(await BalanceAsync() == 1000, "an altered payment rolls back the sale");
            await relay.FlushCashSalesAsync(cache, token);
            var duplicate = await cashier.SubmitSaleAsync(request, token);
            var wrongReceipt = request.Clone();
            wrongReceipt.ReceiptId = NewId();
            await ExpectRpcErrorAsync(cashier.SubmitSaleAsync(wrongReceipt, token), StatusCode.AlreadyExists);
            Require(duplicate.Duplicate && await BalanceAsync() == 600, "receipt replay and terminal operation reuse leave one stock movement");

            using var manager = await SignInAsync(approver);
            var source = cache.FindCashReturnSource(cashier.Origin, paid.Id.ToString())!;
            var item = new CashReturnQuantity(product.Id, 133);
            var declineId = Guid.CreateVersion7();
            var proposal = StockCache.ReturnApprovalRequest(declineId, source, cashier.User.Id, [item]);
            var wrongTender = proposal.Clone();
            wrongTender.Receipt.CardRefund = null;
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(wrongTender, token), StatusCode.FailedPrecondition);
            var wrongRefundAmount = proposal.Clone();
            wrongRefundAmount.Receipt.TotalKopecks++;
            wrongRefundAmount.Receipt.CardRefund.AmountKopecks++;
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(wrongRefundAmount, token), StatusCode.FailedPrecondition);
            var wrongSource = proposal.Clone();
            wrongSource.Receipt.CardRefund.OriginalOperationId = NewId();
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(wrongSource, token), StatusCode.FailedPrecondition);
            await ExpectRpcErrorAsync(cashier.ApproveReturnAsync(proposal, token), StatusCode.PermissionDenied);
            var firstApproval = await manager.ApproveReturnAsync(proposal, token);
            await ExpectReturnErrorAsync(cache.SaveCashReturnAsync(declineId, paid.Id, cashier.Origin, cashier.User, [item], firstApproval,
                device, token), CashReturnError.CardRefundRequired);
            var declinedRefund = await cache.RefundByCardAsync(declineId, paid.Id, cashier.Origin, cashier.User, [item], firstApproval,
                device, decline, token);
            Require(declinedRefund is { Status: CardPaymentStatus.Declined, Receipt: null }
                && cache.FindCashReceipt(declineId) is null && await BalanceAsync() == 600, "terminal decline leaves card return stock unchanged");
            await ExpectRpcErrorAsync(stock.PostCustomerReturnAsync(new PostStockReturnRequest
            {
                DocumentId = NewId(), OriginalDocumentId = paid.Id.ToString(),
                Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 133 } }
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            await ExpectRpcErrorAsync(stock.ReverseDocumentAsync(new ReverseDocumentRequest
            {
                DocumentId = NewId(), ReversesDocumentId = paid.Id.ToString()
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);

            var partialId = Guid.CreateVersion7();
            var approval = await manager.ApproveReturnAsync(StockCache.ReturnApprovalRequest(partialId, source, cashier.User.Id, [item]), token);
            var lostRefund = new InterruptedTerminal(terminal, commitPayment: true);
            await ExpectFiscalFailureAsync<IOException>(cache.RefundByCardAsync(partialId, paid.Id, cashier.Origin, cashier.User,
                [item], approval, device, lostRefund, token, author));
            await ExpectShiftErrorAsync(cache.CloseCashShiftAsync(shift.Id, actor, device, token), FiscalShiftError.PendingReceipts);
            Require(cache.FindPendingCardSale(cashier.Origin, cashier.User.Id)?.OriginalTerminalOperationId == paid.TerminalOperationId
                && cache.FindCashReceipt(partialId) is null && await BalanceAsync() == 600,
                "a lost refund response keeps its original payment and manager approval in the pending operation");
            cache = new StockCache(file);
            terminal = new CardTerminalEmulator(terminalFile);
            await relay.ReconcilePreviousCardPaymentsAsync(cache, terminal, token);
            var partial = cache.FindCashReceipt(partialId) ?? throw new InvalidOperationException("Missing recovered card refund.");
            Require(partial.Id == partialId && partial.CardTotalKopecks == 33 && partial.VatKopecks == 3 && partial.CashTotalKopecks == 0
                && cache.FindCashReturnApproval(partial.Id)?.Id == approval.Id
                && cache.FindPendingRefundPayout(cashier.Origin, cashier.User.Id) is null, "card refund recovery keeps the original approval and pays no cash");
            var unsettledId = Guid.CreateVersion7();
            var otherItem = new CashReturnQuantity(product.Id, 267);
            var premature = StockCache.ReturnApprovalRequest(unsettledId, source, otherCashier.User.Id, [otherItem]);
            var prematureApproval = await manager.ApproveReturnAsync(premature, token);
            await ExpectReturnErrorAsync(cache.RefundByCardAsync(unsettledId, paid.Id, otherCashier.Origin, otherCashier.User,
                [otherItem], prematureApproval, device, terminal, token), CashReturnError.CardRefundPending);
            await relay.FiscalizeCashSalesAsync(cache, device, token);
            Require(cache.FindFiscalConfirmation(partial.Id) is not null,
                "second cashier can complete fiscalization of the signed return with the original approval");
            var requestPartial = partial.ToReturnRequest(approval.Id);
            var changedRefund = requestPartial.Clone();
            changedRefund.CardRefund.OperationId = NewId();
            await ExpectRpcErrorAsync(cashier.SubmitReturnAsync(changedRefund, token), StatusCode.PermissionDenied);
            await relay.FlushCashSalesAsync(cache, token);
            Require((await cashier.SubmitReturnAsync(requestPartial, token)).Duplicate && await BalanceAsync() == 733,
                "repeating a card refund restores stock only once");
            var remainingId = Guid.CreateVersion7();
            var remaining = cache.FindCashReturnSource(cashier.Origin, paid.Id.ToString())!;
            var remainingApproval = await manager.ApproveReturnAsync(
                StockCache.ReturnApprovalRequest(remainingId, remaining, otherCashier.User.Id, [otherItem]), token);
            var finalRefund = await cache.RefundByCardAsync(remainingId, paid.Id, otherCashier.Origin, otherCashier.User,
                [otherItem], remainingApproval, device, terminal, token, relay);
            await author.FiscalizeCashSalesAsync(cache, device, token);
            await author.FlushCashSalesAsync(cache, token);
            Require(finalRefund.Receipt is { CardTotalKopecks: 67, VatKopecks: 6, CashTotalKopecks: 0 }
                && await BalanceAsync() == 1000, "last return restores exact cents, VAT and stock");
            var overpayment = new CardPaymentRequest(Guid.CreateVersion7(), Guid.CreateVersion7(), paid.RegisterId, 1, paid.TerminalOperationId);
            Require((await terminal.PayAsync(overpayment, token)).Status == CardPaymentStatus.Declined,
                "the terminal rejects a credit above the original payment");

            var report = await cache.CloseCashShiftAsync(shift.Id, actor, device, token);
            Require(report.SaleCount == 1 && report.TotalKopecks == 100 && report.CardPaidKopecks == 100 && report.CardReturnedKopecks == 100
                && report.Returns is { Count: 2, TotalKopecks: 100, VatKopecks: 9 }
                && report.Drawer.BalanceKopecks == shift.OpeningCashKopecks, "Z separates card payments from cash in the drawer");
            Console.WriteLine("Card sales and refunds passed: declines, recovery after lost replies, relay between cashiers, exact replay and drawer totals.");
        }

        async Task CheckBonusPaymentsAsync(StockCache cache, RegisterSession cashier, RegisterSession otherCashier,
            IFiscalShiftDevice device, FiscalOperator actor)
        {
            var shift = await device.OpenShiftAsync(Guid.CreateVersion7(), actor, token);
            var cardSnapshot = await ReadBonusCardAsync();
            var seed = await cache.SaveCashSaleAsync(WithCard(200), warehouse.Id, cashier.User, 50, device, token);
            await cache.FiscalizePendingCashSalesAsync(cashier.Origin, cashier.User.Id, device, token);
            await cashier.FlushCashSalesAsync(cache, token);
            Require((await ReadBonusCardAsync()).AvailableKopecks == 5 && await BalanceAsync() == 800, "seed five available bonus kopecks");

            var reservationService = new Loyalty.LoyaltyClient(cashierChannel);
            var attempts = Enumerable.Range(0, 2).Select(_ =>
            {
                var draft = seed.ToSaleRequest();
                draft.ReceiptId = NewId();
                draft.RegisterId = NewId();
                draft.BonusCard.ReservationId = NewId();
                draft.BonusCard.PaymentKopecks = 5;
                return draft;
            }).ToArray();
            await ExpectRpcErrorAsync(otherCashier.SubmitSaleAsync(attempts[0], token), StatusCode.FailedPrecondition);
            var won = (await Task.WhenAll(attempts.Select(TryReserveAsync))).OfType<SubmitRegisterSaleRequest>().Single();
            Require((await ReadBonusCardAsync()) is { AvailableKopecks: 0, BalanceKopecks: 5 } && await BalanceAsync() == 800,
                "two registers contend for one available balance without posting a sale");
            Require((await reservationService.ReserveBonusPaymentAsync(won, cancellationToken: token)).Id == won.BonusCard.ReservationId,
                "the successful reservation responds idempotently");
            var changed = won.Clone();
            changed.BonusCard.PaymentKopecks = 4;
            await ExpectRpcErrorAsync(otherCashier.SubmitSaleAsync(changed, token), StatusCode.FailedPrecondition);
            var release = new ReleaseBonusPaymentRequest
            {
                ReservationId = won.BonusCard.ReservationId, ReceiptId = won.ReceiptId, RegisterId = won.RegisterId, CacheEpoch = won.CacheEpoch
            };
            await ExpectRpcErrorAsync(loyalty.ReleaseBonusPaymentAsync(release, cancellationToken: token).ResponseAsync,
                StatusCode.PermissionDenied);
            using (var fixture = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
            {
                fixture.Open();
                using var persist = fixture.CreateCommand();
                persist.CommandText = """
                    INSERT INTO pending_bonus_payment(receipt_id, reservation_id, server, cashier_id, register_id, epoch, amount_kopecks)
                    VALUES ($receipt, $reservation, $origin, $cashier, $register, $epoch, 5);
                    """;
                persist.Parameters.AddWithValue("$receipt", won.ReceiptId);
                persist.Parameters.AddWithValue("$reservation", won.BonusCard.ReservationId);
                persist.Parameters.AddWithValue("$origin", otherCashier.Origin);
                persist.Parameters.AddWithValue("$cashier", otherCashier.User.Id);
                persist.Parameters.AddWithValue("$register", won.RegisterId);
                persist.Parameters.AddWithValue("$epoch", won.CacheEpoch);
                persist.ExecuteNonQuery();
            }
            await otherCashier.FlushCashSalesAsync(new StockCache(file), token);
            Require((await ReadBonusCardAsync()).AvailableKopecks == 5, "a restart releases a reserve with no locally committed payment");
            Require((await reservationService.ReleaseBonusPaymentAsync(release, cancellationToken: token)).Id == release.ReservationId,
                "a release responds idempotently");
            await ExpectRpcErrorAsync(reservationService.ReserveBonusPaymentAsync(won, cancellationToken: token).ResponseAsync,
                StatusCode.FailedPrecondition);

            var mixed = await cashier.SaveCashSaleWithBonusAsync(cache, WithCard(400), warehouse.Id, 100, 5, device, token);
            Require(mixed.TotalKopecks == 100 && mixed.CashTotalKopecks == 95 && mixed.ChangeKopecks == 5
                && mixed.BonusPaymentKopecks == 5 && mixed.BonusReservationId is not null,
                "mixed receipt preserves the split payment and exact change");
            var restarted = new StockCache(file);
            await cashier.FlushCashSalesAsync(restarted, token);
            Require((await ReadBonusCardAsync()).AvailableKopecks == 0 && await BalanceAsync() == 800,
                "recovery preserves a committed receipt's reserve while it waits for fiscal confirmation");
            await restarted.FiscalizePendingCashSalesAsync(cashier.Origin, cashier.User.Id, device, token);
            await cashier.FlushCashSalesAsync(restarted, token);
            Require((await ReadBonusCardAsync()).BalanceKopecks == 9
                && (await cashier.SubmitSaleAsync(mixed.ToSaleRequest(), token)).Duplicate && await BalanceAsync() == 400,
                "posted sale spends five points once and earns nine from the cash portion");
            var ownerChannel = BenchmarkAccess.Authorized(channel, await BenchmarkAccess.LoginAsync(channel, address, cashier.User.Login, password, token));
            await ExpectRpcErrorAsync(new Loyalty.LoyaltyClient(ownerChannel).ReleaseBonusPaymentAsync(new ReleaseBonusPaymentRequest
            {
                ReservationId = mixed.BonusReservationId!.Value.ToString(), ReceiptId = mixed.Id.ToString(),
                RegisterId = mixed.RegisterId.ToString(), CacheEpoch = mixed.CatalogEpoch
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);

            using var manager = await SignInAsync(approver);
            var half = await RefundAsync(mixed, 200);
            Require(half.CashTotalKopecks == 47 && half.BonusPaymentKopecks == 3 && (await ReadBonusCardAsync()).BalanceKopecks == 8,
                "partial refund restores the proportional bonus and returns the proportional cash");
            var rest = await RefundAsync(mixed, 200);
            Require(rest.CashTotalKopecks == 48 && rest.BonusPaymentKopecks == 2 && (await ReadBonusCardAsync()).BalanceKopecks == 5,
                "full mixed refund restores exactly the original payment split");

            var bonusOnly = await cashier.SaveCashSaleWithBonusAsync(restarted, WithCard(20), warehouse.Id, 0, 5, device, token);
            await restarted.FiscalizePendingCashSalesAsync(cashier.Origin, cashier.User.Id, device, token);
            await cashier.FlushCashSalesAsync(restarted, token);
            Require(bonusOnly.CashTotalKopecks == 0 && (await ReadBonusCardAsync()).BalanceKopecks == 0, "a full bonus payment requires zero cash");
            var onlyReturn = await RefundAsync(bonusOnly, 20);
            var report = await restarted.CloseCashShiftAsync(shift.Id, actor, device, token);
            Require(onlyReturn.CashTotalKopecks == 0 && onlyReturn.BonusPaymentKopecks == 5
                && report.BonusPaidKopecks == 10 && report.BonusReturnedKopecks == 10
                && report.Drawer.BalanceKopecks == shift.OpeningCashKopecks + 50
                && (await ReadBonusCardAsync()).BalanceKopecks == 5, "bonus-only refund requires no cash payout and drawer totals exclude bonus tenders");
            await stock.ReverseDocumentAsync(new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = seed.Id.ToString() },
                cancellationToken: token);
            Require((await ReadBonusCardAsync()).BalanceKopecks == 0 && await BalanceAsync() == 1000, "fixture closes with its original stock and bonus balance");

            SaleBasket WithCard(long quantity)
            {
                var basket = Basket(cache, cashier, quantity);
                basket.SetBonusCard(cardSnapshot);
                return basket;
            }

            async Task<SubmitRegisterSaleRequest?> TryReserveAsync(SubmitRegisterSaleRequest request)
            {
                try
                {
                    await reservationService.ReserveBonusPaymentAsync(request, cancellationToken: token);
                    return request;
                }
                catch (RpcException problem) when (problem.StatusCode == StatusCode.FailedPrecondition)
                {
                    return null;
                }
            }

            async Task<CashReceipt> RefundAsync(CashReceipt source, long quantity)
            {
                var origin = restarted.FindCashReturnSource(cashier.Origin, source.Id.ToString())!;
                var item = new CashReturnQuantity(product.Id, quantity);
                var id = Guid.CreateVersion7();
                var approval = await manager.ApproveReturnAsync(StockCache.ReturnApprovalRequest(id, origin, cashier.User.Id, [item]), token);
                var refund = await restarted.SaveCashReturnAsync(id, source.Id, cashier.Origin, cashier.User, [item], approval, device, token);
                await restarted.FiscalizePendingCashSalesAsync(cashier.Origin, cashier.User.Id, device, token);
                await cashier.FlushCashSalesAsync(restarted, token);
                if (refund.CashTotalKopecks > 0)
                {
                    restarted.ConfirmRefundPayout(refund.Id, cashier.Origin, cashier.User.Id);
                }
                return refund;
            }
        }

        async Task CheckCashReturnsAsync(StockCache cache, CashReceipt original, RegisterSession refundCashier,
            RegisterSession saleCashier, IFiscalShiftDevice device, FiscalShift refundShift, FiscalOperator actor)
        {
            var source = cache.FindCashReturnSource(refundCashier.Origin, original.Id.ToString("N")[^12..]);
            Require(source?.Receipt.Id == original.Id && source.Items.Single().AvailableMilli == 1000,
                "second cashier can find the original device-confirmed receipt");
            var firstId = Guid.CreateVersion7();
            var quantity = new CashReturnQuantity(product.Id, 333);
            var baseline = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
            var proposal = StockCache.ReturnApprovalRequest(firstId, source!, refundCashier.User.Id, [quantity]);
            var selfApproval = proposal.Clone();
            selfApproval.CashierId = saleCashier.User.Id;
            using var manager = await SignInAsync(approver);
            await ExpectRpcErrorAsync(manager.ListWarehousesAsync(token), StatusCode.PermissionDenied);
            await ExpectRpcErrorAsync(manager.SubmitReturnAsync(proposal.Receipt, token), StatusCode.PermissionDenied);
            await ExpectRpcErrorAsync(refundCashier.ApproveReturnAsync(proposal, token), StatusCode.PermissionDenied);
            await ExpectRpcErrorAsync(saleCashier.ApproveReturnAsync(selfApproval, token), StatusCode.PermissionDenied);
            await ExpectRpcErrorAsync(refundCashier.SubmitReturnAsync(proposal.Receipt, token), StatusCode.PermissionDenied);
            // Schema-valid, independently incorrect receipt amounts must be refused at approval,
            // not only later on replay of an already approved body.
            var xBefore = await device.ReadXReportAsync(refundShift.Id, actor, token);
            foreach (Action<SubmitRegisterReturnRequest> change in new Action<SubmitRegisterReturnRequest>[]
                { r => r.TotalKopecks++, r => r.VatKopecks++, r => r.DiscountKopecks++, r => r.BonusPaymentKopecks++ })
            {
                var mismatch = proposal.Clone();
                change(mismatch.Receipt);
                await ExpectRpcErrorAsync(manager.ApproveReturnAsync(mismatch, token), StatusCode.FailedPrecondition);
            }
            Require(cache.FindCashReceipt(firstId) is null && await BalanceAsync() == 0
                && (await device.ReadXReportAsync(refundShift.Id, actor, token)).Returns == xBefore.Returns,
                "incorrect cash return amounts reach neither stock nor the fiscal emulator");
            var approval = await manager.ApproveReturnAsync(proposal, token);
            Require(approval.ManagerId == approver.Id && approval.CashierId == refundCashier.User.Id
                && approval.Receipt.Equals(proposal.Receipt)
                && approval.Equals(await manager.ApproveReturnAsync(proposal, token)), "manager approval is scoped and repeatable");
            var changed = proposal.Clone();
            changed.Receipt.TotalKopecks++;
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(changed, token), StatusCode.AlreadyExists);
            changed.Receipt.ApprovalId = approval.Id;
            await ExpectRpcErrorAsync(refundCashier.SubmitReturnAsync(changed.Receipt, token), StatusCode.PermissionDenied);
            var changedQuantity = proposal.Receipt.Clone();
            changedQuantity.ApprovalId = approval.Id;
            changedQuantity.Lines[0].QuantityMilli++;
            await ExpectRpcErrorAsync(refundCashier.SubmitReturnAsync(changedQuantity, token), StatusCode.PermissionDenied);
            var changedDiscount = proposal.Receipt.Clone();
            changedDiscount.ApprovalId = approval.Id;
            changedDiscount.DiscountKopecks++;
            await ExpectRpcErrorAsync(refundCashier.SubmitReturnAsync(changedDiscount, token), StatusCode.PermissionDenied);
            var invalid = approval.Clone();
            invalid.ManagerId = refundCashier.User.Id;
            await ExpectReturnErrorAsync(cache.SaveCashReturnAsync(firstId, original.Id, refundCashier.Origin, refundCashier.User,
                [quantity], invalid, device, token), CashReturnError.ApprovalRequired);
            var first = await cache.SaveCashReturnAsync(firstId, original.Id, refundCashier.Origin, refundCashier.User,
                [quantity], approval, device, token);
            var retry = await cache.SaveCashReturnAsync(firstId, original.Id, refundCashier.Origin, refundCashier.User,
                [quantity], approval, device, token);
            Require(first.TotalKopecks == 83 && first.VatKopecks == 8 && first.Lines.Single().DiscountKopecks == 83 && first.ShiftId == refundShift.Id
                && first.CashierId == refundCashier.User.Id && first.CreatedAt == retry.CreatedAt
                && approval.Equals(new StockCache(file).FindCashReturnApproval(firstId)),
                "partial refund prorates the original price and persists the cashier, manager approval and shift");
            await ExpectReturnErrorAsync(cache.SaveCashReturnAsync(firstId, original.Id, refundCashier.Origin, refundCashier.User,
                [quantity with { QuantityMilli = 334 }], approval, device, token), CashReturnError.Conflict);
            await ExpectRpcErrorAsync(stock.PostCustomerReturnAsync(new PostStockReturnRequest
            {
                DocumentId = NewId(), OriginalDocumentId = original.Id.ToString(),
                Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 100 } }
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            var staleQuote = proposal.Clone();
            staleQuote.Receipt.ReceiptId = NewId();
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(staleQuote, token), StatusCode.FailedPrecondition);
            var second = await SaveApprovedReturnAsync(saleCashier, quantity);
            var remainder = await SaveApprovedReturnAsync(refundCashier, quantity with { QuantityMilli = 334 });
            Require(second.TotalKopecks == 84 && remainder.TotalKopecks == 83
                && new[] { first, second, remainder }.Sum(item => item.VatKopecks) == original.VatKopecks
                && new[] { first, second, remainder }.SelectMany(item => item.Lines).Sum(line => line.DiscountKopecks)
                    == original.Lines.Single().DiscountKopecks,
                "partial refunds reconcile to the total, VAT and discount down to the kopeck");
            await ExpectReturnErrorAsync(cache.SaveCashReturnAsync(Guid.CreateVersion7(), original.Id, refundCashier.Origin,
                refundCashier.User, [quantity], approval, device, token), CashReturnError.ExceedsRemaining);
            await refundCashier.FlushCashSalesAsync(cache, token);
            Require(await BalanceAsync() == 0 && cache.FindPendingRefundPayout(refundCashier.Origin, refundCashier.User.Id) is null,
                "an unconfirmed return stays out of stock and out of payouts");
            await cache.FiscalizePendingCashSalesAsync(refundCashier.Origin, refundCashier.User.Id, device, token);
            Require(cache.FindFiscalConfirmation(first.Id)?.OriginalReceiptId == original.Id
                && cache.FindPendingRefundPayout(refundCashier.Origin, refundCashier.User.Id)?.Id == first.Id
                && cache.FindPendingRefundPayout(saleCashier.Origin, saleCashier.User.Id) is null
                && cache.FindFiscalConfirmation(remainder.Id) is null,
                "the third partial refund waits for the earlier refund of another cashier");
            using (var fixture = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
            {
                fixture.Open();
                using var legacy = fixture.CreateCommand();
                legacy.CommandText = """
                    DELETE FROM cash_return_approval WHERE receipt_id = $receipt;
                    UPDATE cash_sale SET event = $legacy, event_sha256 = $checksum WHERE receipt_id = $receipt;
                    """;
                legacy.Parameters.AddWithValue("$receipt", second.Id.ToString());
                var legacyPayload = second.ToReturnRequest().ToByteArray();
                legacy.Parameters.AddWithValue("$legacy", legacyPayload);
                legacy.Parameters.AddWithValue("$checksum", SHA256.HashData(legacyPayload));
                Require(legacy.ExecuteNonQuery() == 2, "legacy queued return fixture");
            }
            await cache.FiscalizePendingCashSalesAsync(saleCashier.Origin, saleCashier.User.Id, device, token);
            Require(cache.FindUnapprovedCashReturn(saleCashier.Origin, saleCashier.User.Id)?.Id == second.Id
                && cache.FindFiscalConfirmation(second.Id) is null, "an older queued return awaits approval before reaching the fiscal device");
            var recoveredApproval = await manager.ApproveReturnAsync(StockCache.ReturnApprovalRequest(second), token);
            cache.AttachCashReturnApproval(second.Id, saleCashier.Origin, saleCashier.User.Id, recoveredApproval);
            cache.AttachCashReturnApproval(second.Id, saleCashier.Origin, saleCashier.User.Id, recoveredApproval);
            Require(cache.FindUnapprovedCashReturn(saleCashier.Origin, saleCashier.User.Id) is null
                && cache.FindCashReceipt(second.Id)?.CreatedAt == second.CreatedAt, "approval restores an older return with the same receipt identity");
            await cache.FiscalizePendingCashSalesAsync(saleCashier.Origin, saleCashier.User.Id, device, token);
            await cache.FiscalizePendingCashSalesAsync(refundCashier.Origin, refundCashier.User.Id, device, token);
            Require(cache.FindFiscalConfirmation(first.Id)!.DocumentNumber + 1 == cache.FindFiscalConfirmation(second.Id)!.DocumentNumber
                && cache.FindFiscalConfirmation(second.Id)!.DocumentNumber + 1 == cache.FindFiscalConfirmation(remainder.Id)!.DocumentNumber
                && cache.FindPendingRefundPayout(saleCashier.Origin, saleCashier.User.Id)?.Id == second.Id,
                "the fiscal sequence and payout owners match the partial refunds");
            await ExpectShiftErrorAsync(cache.CloseCashShiftAsync(refundShift.Id, actor, device, token), FiscalShiftError.PendingReceipts);
            var firstRequest = first.ToReturnRequest(approval.Id);
            var wrongRegister = firstRequest.Clone();
            wrongRegister.RegisterId = NewId();
            await ExpectRpcErrorAsync(refundCashier.SubmitReturnAsync(wrongRegister, token), StatusCode.PermissionDenied);
            var initial = await refundCashier.SubmitReturnAsync(firstRequest, token);
            Require(!initial.Duplicate && initial.BonusDeltaKopecks == -20 && (await ReadBonusCardAsync()).BalanceKopecks == 42
                && await BalanceAsync() == 333, "partial return removes the corresponding bonus before acknowledgement");
            // The two cashiers can flush different local queues. A later receipt retains its
            // reserved rounding boundary even when its server post arrives before the middle one.
            await ExpectRpcErrorAsync(stock.ReverseDocumentAsync(new ReverseDocumentRequest
            {
                DocumentId = NewId(), ReversesDocumentId = first.Id.ToString()
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            var lastRequest = remainder.ToReturnRequest(cache.FindCashReturnApproval(remainder.Id)!.Id);
            Require(!(await refundCashier.SubmitReturnAsync(lastRequest, token)).Duplicate && await BalanceAsync() == 667,
                "out-of-order last partial refund uses its approved rounding interval");
            await refundCashier.FlushCashSalesAsync(cache, token);
            await saleCashier.FlushCashSalesAsync(cache, token);
            var acknowledged = await refundCashier.SubmitReturnAsync(firstRequest, token);
            Require(acknowledged.Duplicate && acknowledged.JournalSequence == initial.JournalSequence && acknowledged.BonusDeltaKopecks == -20
                && cache.FindCashBonusDelta(first.Id) == -20 && (await ReadBonusCardAsync()).BalanceKopecks == 0 && await BalanceAsync() == 1000,
                "return queue restores the original stock and bonus balance without duplicating the first return");
            await ExpectRpcErrorAsync(saleCashier.SubmitReturnAsync(firstRequest, token), StatusCode.PermissionDenied);
            var tooMuch = proposal.Clone();
            tooMuch.Receipt.ReceiptId = NewId();
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(tooMuch, token), StatusCode.FailedPrecondition);
            var entries = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = baseline.CheckedEntries },
                cancellationToken: token);
            var firstEntries = entries.Entries.Where(item => item.SubjectId == firstRequest.ReceiptId).ToArray();
            Require(firstEntries.Count(item => item.Action == "register.return_approved" && item.ActorId == approver.Id) == 1
                && firstEntries.Count(item => item.Action == "register.return.approval_used" && item.ActorId == approver.Id) == 1
                && firstEntries.Count(item => item.Action == "event.appended" && item.ActorId == refundCashier.User.Id) == 1,
                "approval and its use identify the manager, posting identifies the cashier, and retries produce no new records");
            foreach (var receipt in new[] { first, remainder })
            {
                cache.ConfirmRefundPayout(receipt.Id, refundCashier.Origin, refundCashier.User.Id);
            }
            cache.ConfirmRefundPayout(second.Id, saleCashier.Origin, saleCashier.User.Id);
            cache.ConfirmRefundPayout(first.Id, refundCashier.Origin, refundCashier.User.Id);
            Require(cache.FindPendingRefundPayout(refundCashier.Origin, refundCashier.User.Id) is null
                && cache.FindCashReturnSource(refundCashier.Origin, original.Id.ToString())?.Items.Single().AvailableMilli == 0
                && await BalanceAsync() == 1000, "payout confirmations are repeatable and the source is fully returned");

            var returnReversal = new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = first.Id.ToString() };
            await stock.ReverseDocumentAsync(returnReversal, cancellationToken: token);
            Require((await ReadBonusCardAsync()).BalanceKopecks == 21 && await BalanceAsync() == 667,
                "reversing a partial return recalculates the bonus balance to the correct rounded total");
            Require((await stock.ReverseDocumentAsync(returnReversal, cancellationToken: token)).Duplicate
                && (await ReadBonusCardAsync()).BalanceKopecks == 21, "return reversal remains idempotent");
            var officeReturn = new PostStockReturnRequest
            {
                DocumentId = NewId(), OriginalDocumentId = original.Id.ToString(),
                Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 333 } }
            };
            await stock.PostCustomerReturnAsync(officeReturn, cancellationToken: token);
            Require((await ReadBonusCardAsync()).BalanceKopecks == 0 && await BalanceAsync() == 1000,
                "an office return of the same quantities adjusts bonuses without a cash register payload");
            foreach (var document in new[] { officeReturn.DocumentId, second.Id.ToString(), remainder.Id.ToString() })
            {
                await stock.ReverseDocumentAsync(new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = document },
                    cancellationToken: token);
            }
            Require((await ReadBonusCardAsync()).BalanceKopecks == 62 && await BalanceAsync() == 0, "reversing all returns restores earned bonuses");
            await stock.ReverseDocumentAsync(new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = original.Id.ToString() },
                cancellationToken: token);
            Require((await ReadBonusCardAsync()).BalanceKopecks == 0 && await BalanceAsync() == 1000,
                "reversing the original sale removes its bonus and restores stock");

            // Older register sales could omit all pricing. The server may not quote them
            // from today's price list or accept an amount supplied by the return.
            var legacySale = new SubmitRegisterSaleRequest
            {
                ReceiptId = NewId(), RegisterId = original.RegisterId.ToString(), CacheEpoch = original.CatalogEpoch,
                WarehouseId = warehouse.Id, Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 1000 } }
            };
            await saleCashier.SubmitSaleAsync(legacySale, token);
            var unpriced = proposal.Clone();
            unpriced.Receipt.ReceiptId = NewId();
            unpriced.Receipt.OriginalReceiptId = legacySale.ReceiptId;
            await ExpectRpcErrorAsync(manager.ApproveReturnAsync(unpriced, token), StatusCode.FailedPrecondition);
            await stock.ReverseDocumentAsync(new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = legacySale.ReceiptId },
                cancellationToken: token);
            Require(await BalanceAsync() == 1000, "unpriced register sale was not refunded automatically");

            async Task<CashReceipt> SaveApprovedReturnAsync(RegisterSession cashier, CashReturnQuantity item)
            {
                var id = Guid.CreateVersion7();
                var current = cache.FindCashReturnSource(cashier.Origin, original.Id.ToString())!;
                var decision = await manager.ApproveReturnAsync(StockCache.ReturnApprovalRequest(id, current, cashier.User.Id, [item]), token);
                return await cache.SaveCashReturnAsync(id, original.Id, cashier.Origin, cashier.User, [item], decision, device, token);
            }
        }

        async Task<FiscalCashMovement?> TryWithdrawAsync(IFiscalShiftDevice device, Guid shiftId, FiscalOperator actor, long amount)
        {
            try
            {
                return await device.MoveCashAsync(Guid.CreateVersion7(), shiftId, actor, FiscalCashMovementKind.Withdrawal, amount, token);
            }
            catch (FiscalShiftException problem) when (problem.Error == FiscalShiftError.InsufficientDrawerCash)
            {
                return null;
            }
        }
    }

    public static async Task ExitAfterFiscalCommitAsync(string cashFile, string deviceFile, Guid receiptId)
    {
        var receipt = new StockCache(cashFile).FindCashReceipt(receiptId)
            ?? throw new InvalidOperationException("Crash fixture receipt is missing.");
        await new CashFiscalEmulator(deviceFile).FiscalizeSaleAsync(receipt, CancellationToken.None);
        Environment.Exit(InterruptedExitCode);
    }

    private static async Task InterruptAfterDeviceCommitAsync(string cashFile, string deviceFile, Guid id, CancellationToken token)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Benchmark executable not found.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(CashSaleScenario).Assembly.Location);
        }

        start.ArgumentList.Add("fiscal-crash-fixture");
        start.ArgumentList.Add(cashFile);
        start.ArgumentList.Add(deviceFile);
        start.ArgumentList.Add(id.ToString());
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Crash fixture process did not start.");
        try
        {
            await child.WaitForExitAsync(token);
            Require(child.ExitCode == InterruptedExitCode, "process exits after the device commits the fiscal document");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "cash_fixture", SourceId = NewId() };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static void ExpectHeldError(Action action)
    {
        try
        {
            action();
        }
        catch (BasketException problem) when (problem.Error == BasketError.HeldBasketChanged)
        {
            return;
        }

        throw new InvalidOperationException("Expected a held basket to be unavailable.");
    }

    private static async Task ExpectCashErrorAsync(Task work, CashPaymentError expected)
    {
        try
        {
            await work;
        }
        catch (CashPaymentException exception) when (exception.Error == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected payment error {expected}.");
    }

    private static async Task ExpectShiftErrorAsync(Task work, FiscalShiftError expected)
    {
        try
        {
            await work;
        }
        catch (FiscalShiftException exception) when (exception.Error == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected fiscal shift error {expected}.");
    }

    private static async Task ExpectReturnErrorAsync(Task work, CashReturnError expected)
    {
        try
        {
            await work;
        }
        catch (CashReturnException problem) when (problem.Error == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected refund error {expected}.");
    }

    private static async Task ExpectRpcErrorAsync(Task response, StatusCode expected)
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

    private static async Task ExpectFiscalFailureAsync<T>(Task work) where T : Exception
    {
        try
        {
            await work;
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException("Expected a fiscal device error.");
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Cash sale check failed: {scenario}.");
        }
    }

    private sealed class InterruptedFiscalDevice(ICashFiscalDevice emulator, bool issueBeforeFailure) : ICashFiscalDevice
    {
        public FiscalSaleConfirmation? Issued { get; private set; }

        public async Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token)
        {
            if (issueBeforeFailure)
            {
                Issued = await emulator.FiscalizeSaleAsync(receipt, token);
            }

            throw new IOException("Simulated interruption while fiscalizing the receipt.");
        }
    }

    internal sealed class InterruptedTerminal(ICardTerminal terminal, bool commitPayment) : ICardTerminal
    {
        public CardPaymentRequest? Request { get; private set; }
        public int PayCalls { get; private set; }

        public async Task<CardPaymentResult> PayAsync(CardPaymentRequest request, CancellationToken token)
        {
            Request = request;
            PayCalls++;
            if (commitPayment)
            {
                await terminal.PayAsync(request, token);
            }
            throw new IOException("Simulated interruption during card payment.");
        }

        public Task<CardPaymentResult?> FindAsync(CardPaymentRequest request, CancellationToken token) => terminal.FindAsync(request, token);
        public Task<CardPaymentResult> CancelAsync(CardPaymentRequest request, CancellationToken token) => terminal.CancelAsync(request, token);
    }
}
