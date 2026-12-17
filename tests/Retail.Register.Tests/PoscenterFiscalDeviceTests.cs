using Retail.Inventory.V1;
using Xunit;

namespace Retail.Register.Tests;

public sealed class PoscenterFiscalDeviceTests
{
    [Theory]
    [InlineData(3, true, true)]
    [InlineData(3, false, true)]
    [InlineData(1, false, false)]
    public void SerialStatusReportsHardwareWithoutJournalOrFiscalCommands(int mode, bool shiftOpen, bool readsStorage)
    {
        var hardware = new DriverFixture { Mode = mode };
        if (shiftOpen)
        {
            hardware.OpenShift(); // Prepare an already-open synthetic shift, outside the status call.
        }
        var status = PoscenterFiscalDevice.ReadSerialStatus(() => hardware);
        Assert.Null(status.OpenShift);
        Assert.Equal(shiftOpen, status.HardwareShiftOpen);
        Assert.Equal(shiftOpen ? 7 : (int?)null, status.HardwareShiftNumber);
        Assert.False(status.CanOpenShift);
        Assert.Equal(mode != 3, status.Attention is not null);
        Assert.Equal(readsStorage, status.Storage.HasDocumentsRemaining);
        Assert.Equal(readsStorage ? 5000 : 0, status.Storage.DocumentsRemaining);
        Assert.Equal(new[] { "state" }.Concat(readsStorage ? ["storage", "dispose"] : ["dispose"]), hardware.ReadTrace);
        Assert.Equal(shiftOpen ? 1 : 0, hardware.Opens);
        Assert.Equal(0, hardware.Closes + hardware.Receipts + hardware.CashMovements + hardware.XReports + hardware.Cancels);
        var json = System.Text.Json.JsonSerializer.Serialize(status);
        Assert.Contains(shiftOpen ? "\"HardwareShiftOpen\":true" : "\"HardwareShiftOpen\":false", json);
        Assert.Equal(shiftOpen, json.Contains("\"HardwareShiftNumber\":7", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(100_000, 10_057, 914)]
    [InlineData(25_000, 3_333, 303)]
    public void LargeQuantityPreservesTotalAndVatWithinDriverRounding(long quantity, long total, long vat)
    {
        var line = new BasketLine(new BasketProduct("item", "Товар", "pc", 0),
            new BasketPrice("price", 220, true, "10", VatTreatment.Rate, 1000), quantity, total, vat);
        var positions = PoscenterReceipt.Positions(line).ToArray();
        Assert.Equal(2, positions.Length);
        Assert.Equal(quantity, positions.Sum(position => position.QuantityMilli));
        Assert.Equal(total, positions.Sum(position => position.TotalKopecks));
        Assert.Equal(vat, positions.Sum(position => position.VatKopecks));
        Assert.All(positions, position =>
        {
            var rounded = Math.Round(position.PriceKopecks * (position.QuantityMilli / 1000m), MidpointRounding.AwayFromZero);
            Assert.InRange(Math.Abs(rounded - position.TotalKopecks), 0m, 1m);
        });
    }

    [Fact]
    public async Task CashSaleAndReturnUseOneDocumentPerReceiptAcrossLostResponses()
    {
        var data = Directory.CreateTempSubdirectory("retail-poscenter-");
        try
        {
            var token = CancellationToken.None;
            var hardware = new DriverFixture();
            var actor = new FiscalOperator(Guid.NewGuid(), "cashier");
            var database = Path.Combine(data.FullName, "fiscal.db");
            IFiscalShiftDevice Open() => new PoscenterFiscalDevice(database, () => hardware);
            var device = Open();
            var operation = Guid.NewGuid();
            var shift = await device.OpenShiftAsync(operation, actor, token);
            Assert.Equal(shift, await device.OpenShiftAsync(operation, actor, token));
            Assert.Equal(shift, (await device.ReadStatusAsync(token)).OpenShift?.Shift);
            Assert.Equal(1, hardware.Opens);

            var movementId = Guid.NewGuid();
            hardware.DropCashReply = true;
            await Assert.ThrowsAsync<PoscenterException>(() =>
                device.MoveCashAsync(movementId, shift.Id, actor, FiscalCashMovementKind.Deposit, 1000, token));
            var movement = await Open().MoveCashAsync(movementId, shift.Id, actor, FiscalCashMovementKind.Deposit, 1000, token);
            Assert.Equal(1000, movement.BalanceKopecks);
            Assert.Equal(1, hardware.CashMovements);
            Assert.Equal(movement, await device.ReadLastCashMovementAsync(token));

            var receipt = Receipt(actor, shift, hardware.Now);
            hardware.DropReceiptReply = true;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            Assert.Null(await device.GetOpenShiftAsync(token));
            var restarted = Open();
            var replays = await Task.WhenAll(restarted.FiscalizeSaleAsync(receipt, token), Open().FiscalizeSaleAsync(receipt, token));
            Assert.Equal(replays[0], replays[1]);
            Assert.Equal(receipt.Id, replays[0].ReceiptId);
            Assert.Equal(22, replays[0].DocumentNumber);
            Assert.Equal(1, hardware.Receipts);
            var disconnected = new PoscenterFiscalDevice(database, () => throw new PoscenterException("Offline."));
            Assert.Equal(replays[0], await disconnected.FiscalizeSaleAsync(receipt, token));
            await Assert.ThrowsAsync<FiscalShiftException>(() =>
                restarted.FiscalizeSaleAsync(receipt with { CashReceivedKopecks = 1000, ChangeKopecks = 780 }, token));
            Assert.Equal(1220, await restarted.ReadDrawerBalanceAsync(shift.Id, actor, token));
            Assert.Equal(0, hardware.XReports);

            var refund = receipt with
            {
                Id = Guid.NewGuid(), OriginalReceiptId = receipt.Id, CashReceivedKopecks = 0, ChangeKopecks = 0
            };
            Assert.Equal(receipt.Id, (await restarted.FiscalizeSaleAsync(refund, token)).OriginalReceiptId);
            Assert.Equal(2, hardware.Receipts);
            var report = await restarted.ReadXReportAsync(shift.Id, actor, token);
            Assert.Equal(220, report.TotalKopecks);
            Assert.Equal(220, report.Returns?.TotalKopecks);
            Assert.Equal(1000, report.Drawer.BalanceKopecks);
            Assert.Equal(1, hardware.XReports);
            hardware.DropCloseReply = true;
            await Assert.ThrowsAsync<PoscenterException>(() => restarted.CloseShiftAsync(shift.Id, actor, token));
            var closed = await Open().CloseShiftAsync(shift.Id, actor, token);
            Assert.True(closed.IsClosing);
            Assert.Equal(closed, await Open().ReadLastZReportAsync(token));
            Assert.Equal(1, hardware.Closes);
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MarkedCashSaleBindsEachPackAndRecoversWithoutReissuing()
    {
        var data = Directory.CreateTempSubdirectory("retail-poscenter-marking-");
        try
        {
            var token = CancellationToken.None;
            var com = new MarkingDriverEmulator();
            var hardware = new DriverFixture(com);
            var actor = new FiscalOperator(Guid.NewGuid(), "cashier");
            var path = Path.Combine(data.FullName, "fiscal.db");
            var device = new PoscenterFiscalDevice(path, () => hardware);
            var shift = await device.OpenShiftAsync(Guid.NewGuid(), actor, token);
            Assert.Equal(shift, await device.GetOpenShiftForPaymentAsync(token));
            await Assert.ThrowsAsync<PoscenterException>(() => device.GetOpenShiftForMarkedPaymentAsync(token));
            Assert.Empty(com.Checks);

            var original = Receipt(actor, shift, hardware.Now);
            var stamp = hardware.Now.AddSeconds(-1).ToUnixTimeMilliseconds();
            var first = new BasketMarkingCode("012000000000000421PACK1\u001d93TEST", 8, Guid.NewGuid().ToString(), stamp);
            var second = first with { Code = "012000000000000421PACK2\u001d93TEST", RequestId = Guid.NewGuid().ToString() };
            var receipt = original with
            {
                Marking = new CashMarkingAuthorization(Guid.NewGuid(), shift.DeviceId),
                Lines = [original.Lines[0], original.Lines[0] with
                {
                    Product = original.Lines[0].Product with { Id = "milk", Name = "Молоко" },
                    QuantityMilli = 2000, TotalKopecks = 441, VatKopecks = 41, MarkingCodes = [first, second]
                }],
                TotalKopecks = 661, VatKopecks = 61, CashReceivedKopecks = 700, ChangeKopecks = 39
            };
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            Assert.Empty(com.Positions);
            Assert.Equal(0, hardware.Receipts);

            com.TLVDataHex = "B9 04 01 00 04";
            Assert.Equal(shift, await device.GetOpenShiftForMarkedPaymentAsync(token));
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt with { Marking = null }, token));
            var laterCheck = first with { CheckedAtUnixMilliseconds = hardware.Now.AddSeconds(1).ToUnixTimeMilliseconds() };
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt with
            {
                Lines = [receipt.Lines[0], receipt.Lines[1] with { MarkingCodes = [laterCheck, second] }]
            }, token));
            Assert.Empty(com.Checks);
            com.CheckingStatus = 5;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            Assert.Equal(1, com.Declined);
            Assert.Empty(com.Positions);
            Assert.Equal(0, hardware.Receipts);
            Assert.Equal(0, com.MCCheckResultSavedCount);

            com.CheckingStatus = 15;
            com.FailBinding = true;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            Assert.Equal(1, hardware.Cancels);
            Assert.Empty(com.Positions);
            Assert.Equal(0, hardware.Receipts);

            com.FailBinding = false;
            hardware.DropReceiptReply = true;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            var restarted = new PoscenterFiscalDevice(path, () => hardware);
            Assert.Equal(MarkedFiscalCancellation.Fiscalized,
                await restarted.CancelMarkedReceiptAsync(receipt.Id, shift.DeviceId, shift.Id, token));
            var attempts = com.Checks.Count;
            var result = await restarted.FiscalizeSaleAsync(receipt, token);
            Assert.Equal(result, await restarted.FiscalizeSaleAsync(receipt, token));
            Assert.Equal(attempts, com.Checks.Count);
            Assert.Equal(1, hardware.Receipts);

            Assert.Equal(new[] { 1, 33, 33 }, com.Positions.Select(row => row.Subject));
            Assert.Equal(new[] { 2.20m, 2.21m, 2.20m }, com.Positions.Select(row => row.Total));
            Assert.Equal(new[] { 0.20m, 0.21m, 0.20m }, com.Positions.Select(row => row.Vat));
            Assert.All(com.Positions, row => Assert.Equal(1m, row.Quantity));
            Assert.Empty(com.Positions[0].Tags);
            Assert.Null(com.Positions[0].Mark);
            foreach (var (position, mark) in com.Positions.Skip(1).Zip(new[] { first, second }))
            {
                Assert.Equal(mark.Code, position.Mark);
                Assert.Equal("030", position.Tags[1262]);
                Assert.Equal("21.11.2023", position.Tags[1263]);
                Assert.Equal("1944", position.Tags[1264]);
                Assert.Equal($"UUID={mark.RequestId}&Time={mark.CheckedAtUnixMilliseconds}", position.Tags[1265]);
            }

            var open = receipt with { Id = Guid.NewGuid() };
            hardware.FailBeforeFiscalCommit = true;
            await Assert.ThrowsAsync<PoscenterException>(() => restarted.FiscalizeSaleAsync(open, token));
            Assert.True(com.IsOpen);
            Assert.Equal(MarkedFiscalCancellation.Unknown,
                await restarted.CancelMarkedReceiptAsync(open.Id, Guid.NewGuid(), shift.Id, token));
            Assert.True(com.IsOpen);
            Assert.Equal(MarkedFiscalCancellation.Cancelled,
                await restarted.CancelMarkedReceiptAsync(open.Id, shift.DeviceId, shift.Id, token));
            Assert.False(com.IsOpen);
            Assert.Equal(2, hardware.Cancels);
            var again = new PoscenterFiscalDevice(path, () => hardware);
            Assert.Equal(MarkedFiscalCancellation.Cancelled,
                await again.CancelMarkedReceiptAsync(open.Id, shift.DeviceId, shift.Id, token));
            var disconnected = new PoscenterFiscalDevice(path, () => throw new PoscenterException("Offline."));
            Assert.Equal(MarkedFiscalCancellation.Cancelled,
                await disconnected.CancelMarkedReceiptAsync(open.Id, shift.DeviceId, shift.Id, token));
            await Assert.ThrowsAsync<PoscenterException>(() => again.FiscalizeSaleAsync(open, token));
            Assert.Equal(1, hardware.Receipts);

            var unknown = receipt with { Id = Guid.NewGuid() };
            hardware.DropReceiptReply = true;
            hardware.OmitReference = true;
            await Assert.ThrowsAsync<PoscenterException>(() => again.FiscalizeSaleAsync(unknown, token));
            Assert.Equal(MarkedFiscalCancellation.Unknown,
                await again.CancelMarkedReceiptAsync(unknown.Id, shift.DeviceId, shift.Id, token));
            Assert.Equal(2, hardware.Receipts);
            Assert.Equal(2, hardware.Cancels);
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnidentifiedFiscalDocumentBlocksRetryAndNewPayment()
    {
        var data = Directory.CreateTempSubdirectory("retail-poscenter-review-");
        try
        {
            var token = CancellationToken.None;
            var hardware = new DriverFixture { Mode = 1 };
            var actor = new FiscalOperator(Guid.NewGuid(), "cashier");
            IFiscalShiftDevice Open() => new PoscenterFiscalDevice(Path.Combine(data.FullName, "fiscal.db"), () => hardware);
            var device = Open();
            Assert.False((await device.ReadStatusAsync(token)).CanOpenShift);
            await Assert.ThrowsAsync<PoscenterException>(() => device.OpenShiftAsync(Guid.NewGuid(), actor, token));
            Assert.Equal(0, hardware.Opens);

            hardware.Mode = 3;
            var shift = await device.OpenShiftAsync(Guid.NewGuid(), actor, token);
            var receipt = Receipt(actor, shift, hardware.Now);
            hardware.RejectPreparation = true;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            Assert.Equal(1, hardware.Cancels);
            Assert.Equal(0, hardware.Receipts);
            hardware.DropReceiptReply = true;
            hardware.OmitReference = true;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(receipt, token));
            var restarted = Open();
            await Assert.ThrowsAsync<PoscenterException>(() => restarted.FiscalizeSaleAsync(receipt, token));
            await Assert.ThrowsAsync<PoscenterException>(() => restarted.FiscalizeSaleAsync(receipt with { Id = Guid.NewGuid() }, token));
            Assert.NotNull((await restarted.ReadStatusAsync(token)).Attention);
            Assert.Equal(1, hardware.Receipts);
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    private static CashReceipt Receipt(FiscalOperator actor, FiscalShift shift, DateTimeOffset now) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "server", "epoch", "warehouse", "retail", actor.Id.ToString(), actor.Login, now,
            [new BasketLine(new BasketProduct("item", "Товар", "pc", 0), new BasketPrice("price", 220, true, "10", VatTreatment.Rate, 1000),
                1000, 220, 20)], 220, 20, 500, 280, shift.Id);

    [Fact]
    public async Task MarkedCashReturnUsesTheOriginalCodeAndRecoversOneFiscalDocument()
    {
        var data = Directory.CreateTempSubdirectory("retail-poscenter-marked-return-");
        try
        {
            var token = CancellationToken.None;
            var com = new MarkingDriverEmulator { TLVDataHex = "B9 04 01 00 04" };
            var hardware = new DriverFixture(com);
            var actor = new FiscalOperator(Guid.NewGuid(), "cashier");
            var path = Path.Combine(data.FullName, "fiscal.db");
            PoscenterFiscalDevice Open() => new(path, () => hardware);
            var device = Open();
            var shift = await device.OpenShiftAsync(Guid.NewGuid(), actor, token);
            var first = new BasketMarkingCode("012000000000000421PACK1\u001d93TEST", 8,
                Guid.NewGuid().ToString(), hardware.Now.AddSeconds(-1).ToUnixTimeMilliseconds());
            var second = first with { Code = "012000000000000421PACK2\u001d93TEST" };
            var draft = Receipt(actor, shift, hardware.Now);
            var line = draft.Lines[0] with { QuantityMilli = 2000, TotalKopecks = 441, VatKopecks = 41, MarkingCodes = [first, second] };
            var sale = draft with
            {
                Marking = new CashMarkingAuthorization(Guid.NewGuid(), shift.DeviceId),
                Lines = [line], TotalKopecks = 441, VatKopecks = 41, CashReceivedKopecks = 441, ChangeKopecks = 0
            };
            var original = await device.FiscalizeSaleAsync(sale, token);
            var refundLine = line with { QuantityMilli = 1000, TotalKopecks = 220, VatKopecks = 20, MarkingCodes = [second] };
            var refund = sale with
            {
                Id = Guid.NewGuid(), OriginalReceiptId = sale.Id, Marking = new CashMarkingAuthorization(Guid.NewGuid(), shift.DeviceId),
                Lines = [refundLine], TotalKopecks = 220, VatKopecks = 20, CashReceivedKopecks = 0
            };
            var outside = second with { Code = "012000000000000421NOTSOLD\u001d93TEST" };
            await Assert.ThrowsAsync<CashReturnException>(() =>
                device.FiscalizeSaleAsync(refund with { Lines = [refundLine with { MarkingCodes = [outside] }] }, token));
            Assert.Equal(1, hardware.Receipts);

            com.TLVDataHex = "B9 04 01 00 02";
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(refund, token));
            com.TLVDataHex = "B9 04 01 00 04";
            com.ExpectedItemStatus = 3;
            com.ExpectedCheckType = 2;
            hardware.DropReceiptReply = true;
            await Assert.ThrowsAsync<PoscenterException>(() => device.FiscalizeSaleAsync(refund, token));
            var restarted = Open();
            var fiscal = await restarted.FiscalizeSaleAsync(refund, token);
            Assert.Equal(fiscal, await restarted.FiscalizeSaleAsync(refund, token));
            Assert.Equal(sale.Id, fiscal.OriginalReceiptId);
            Assert.True(fiscal.DocumentNumber > original.DocumentNumber);
            var position = Assert.Single(com.Positions);
            Assert.Equal(second.Code, position.Mark);
            Assert.Equal(2.20m, position.Total);
            Assert.Equal(0.20m, position.Vat);
            Assert.Empty(position.Tags);
            Assert.Equal(new[] { first.Code, second.Code, second.Code }, com.Checks);
            await Assert.ThrowsAsync<CashReturnException>(() => restarted.FiscalizeSaleAsync(refund with { Id = Guid.NewGuid() }, token));
            Assert.Equal(2, hardware.Receipts);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            data.Delete(recursive: true);
        }
    }

    private sealed class DriverFixture(MarkingDriverEmulator? com = null) : IPoscenterDriver
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly Dictionary<int, PoscenterDocument> _documents = new();
        private readonly Dictionary<int, Guid> _references = new();
        private bool _shift;
        private int _last = 20;
        private int _current;
        private decimal _cash;

        public DateTimeOffset Now { get; } = new(2026, 12, 10, 11, 0, 0, TimeSpan.FromHours(3));
        public int Mode { get; set; } = 3;
        public int Opens { get; private set; }
        public int Closes { get; private set; }
        public int XReports { get; private set; }
        public int Receipts { get; private set; }
        public int CashMovements { get; private set; }
        public int Cancels { get; private set; }
        public bool DropReceiptReply { get; set; }
        public bool FailBeforeFiscalCommit { get; set; }
        public bool DropCloseReply { get; set; }
        public bool DropCashReply { get; set; }
        public bool OmitReference { get; set; }
        public bool RejectPreparation { get; set; }

        public List<string> ReadTrace { get; } = [];

        public PoscenterState ReadState()
        {
            ReadTrace.Add("state");
            return new(_id, Mode, _shift, _shift ? 7 : 0, _current, _last, 0, Now);
        }

        public PoscenterStorage ReadStorage()
        {
            ReadTrace.Add("storage");
            return new(Now.AddDays(200), 5000);
        }

        public PoscenterDocument ReadDocument(int number) => _documents[number];
        public bool HasReceiptReference(int number, Guid receiptId) => _references.GetValueOrDefault(number) == receiptId;
        public void ValidateSalesConfiguration()
        {
        }
        public void ValidateMarkingConfiguration() => new PoscenterReceiptCommands(com!, Check).ValidateMarkingConfiguration();
        public void ClearMarkingBuffer() => new PoscenterReceiptCommands(com!, Check).ClearMarkingBuffer();
        public decimal ReadDrawer() => _cash;

        public void OpenShift()
        {
            Opens++;
            _shift = true;
            AddDocument(2, 0, 0);
        }

        public void CloseShift()
        {
            Closes++;
            _shift = false;
            AddDocument(5, 0, 0);
            if (DropCloseReply)
            {
                DropCloseReply = false;
                throw new PoscenterException("Lost Z reply.");
            }
        }

        public void PrintXReport() => XReports++;

        public void MoveCash(FiscalCashMovementKind kind, long amount)
        {
            CashMovements++;
            _cash += kind == FiscalCashMovementKind.Deposit ? amount : -amount;
            if (DropCashReply)
            {
                DropCashReply = false;
                throw new PoscenterException("Lost cash movement reply.");
            }
        }

        public void PrepareReceipt(CashReceipt receipt, FiscalMarkedPosition[] marks, CancellationToken token)
        {
            if (com is not null)
            {
                try
                {
                    new PoscenterReceiptCommands(com, Check).Prepare(receipt, marks, token);
                }
                finally
                {
                    _current = com.IsOpen ? 3 : 0;
                }
                return;
            }

            _current = 3;
            if (RejectPreparation)
            {
                RejectPreparation = false;
                throw new PoscenterException("The terminal rejected a line.");
            }
        }

        public int CommitReceipt(CashReceipt receipt)
        {
            if (FailBeforeFiscalCommit)
            {
                FailBeforeFiscalCommit = false;
                throw new PoscenterException("No reply before commit.");
            }
            Receipts++;
            _current = 0;
            com?.Close();
            _cash += receipt.OriginalReceiptId.HasValue ? -receipt.CashTotalKopecks : receipt.CashTotalKopecks;
            AddDocument(3, receipt.OriginalReceiptId.HasValue ? 2 : 1, receipt.TotalKopecks);
            if (!OmitReference)
            {
                _references[_last] = receipt.Id;
            }
            if (DropReceiptReply)
            {
                DropReceiptReply = false;
                throw new PoscenterException("Lost fiscal reply.");
            }
            return _last;
        }

        public void CancelReceipt()
        {
            Cancels++;
            _current = 0;
            com?.Cancel();
        }

        public void Dispose() => ReadTrace.Add("dispose");

        private void AddDocument(int kind, int operation, long amount)
        {
            _last++;
            _documents.Add(_last, new PoscenterDocument(_last, kind, 7, operation, amount, Now));
        }

        private static void Check(int code, string operation)
        {
            if (code != 0)
            {
                throw new PoscenterException(operation);
            }
        }
    }

    // Public members are exposed to the dynamic binder just like the COM driver's methods and properties.
    public sealed class MarkingDriverEmulator
    {
        private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
        private int _expectedCount;
        public bool IsOpen { get; private set; }
        public bool FailBinding { get; set; }
        public int ExpectedItemStatus { get; set; } = 1;
        public int ExpectedCheckType { get; set; }
        public int CheckingStatus { get; set; } = 15;
        public int Declined { get; private set; }
        public List<string> Checks { get; } = [];
        public List<MarkedDriverPosition> Positions { get; } = [];
        public int RegistrationNumber { get; } = 1;
        public string TLVDataHex { get; set; } = "B9 04 01 00 02";
        public int TagNumber { get; set; }
        public int TagType { get; set; }
        public string TagValueStr { get; set; } = "";
        public string BarcodeHex { get; set; } = "";
        public int CheckItemMode { get; set; }
        public int ItemStatus { get; set; }
        public int MeasureUnit { get; set; }
        public bool DivisionalQuantity { get; set; }
        public int MarkingType2 => 3;
        public int KMServerErrorCode => 0;
        public int KMServerCheckingStatus => CheckingStatus;
        public int MCCheckResultSavedCount => _accepted.Count;
        public int CheckType { get; set; }
        public decimal Price { get; set; }
        public decimal Quantity { get; set; }
        public bool Summ1Enabled { get; set; }
        public decimal Summ1 { get; set; }
        public int Tax1 { get; set; }
        public bool TaxValueEnabled { get; set; }
        public decimal TaxValue { get; set; }
        public int Department { get; set; }
        public int PaymentTypeSign { get; set; }
        public int PaymentItemSign { get; set; }
        public string StringForPrinting { get; set; } = "";
        public string UserAttributeName { get; set; } = "";
        public string UserAttributeValue { get; set; } = "";
        public bool MCOSUSign { get; set; }

        public int FNGetExpirationTime() => 0;
        public int FNRequestRegistrationTLV() => TagNumber == 1209 ? 0 : 1;
        public int FNGetMarkingCodeWorkStatus() => 0;

        public int FNMarkingClearBuffer()
        {
            Assert.False(IsOpen);
            _accepted.Clear();
            return 0;
        }

        public int FNCheckItemBarcode2()
        {
            Assert.False(IsOpen);
            Assert.Equal(ExpectedItemStatus, ItemStatus);
            Assert.Equal(0, CheckItemMode);
            Assert.Equal(0, MeasureUnit);
            Assert.Equal(1m, Quantity);
            Assert.False(DivisionalQuantity);
            Checks.Add(Scan());
            return 0;
        }

        public int FNDeclineMarkingCode()
        {
            Declined++;
            return 0;
        }

        public int FNAcceptMarkingCode() => _accepted.Add(Scan()) ? 0 : 1;

        public int OpenCheck()
        {
            Assert.False(IsOpen);
            Assert.Equal(ExpectedCheckType, CheckType);
            IsOpen = true;
            _expectedCount = _accepted.Count;
            Positions.Clear();
            return 0;
        }

        public int FNOperation()
        {
            Assert.True(IsOpen);
            Assert.Equal(Price, Summ1);
            Assert.True(Summ1Enabled);
            Positions.Add(new MarkedDriverPosition(PaymentItemSign, Quantity, Summ1, TaxValue));
            return 0;
        }

        public int FNSendTagOperation() =>
            IsOpen && TagType == 7 && Positions[^1].Subject == 33 && Positions[^1].Tags.TryAdd(TagNumber, TagValueStr) ? 0 : 1;

        public int FNSendItemBarcode()
        {
            var code = Scan();
            if (FailBinding || !IsOpen || MCOSUSign || Positions[^1] is not { Subject: 33, Mark: null }
                || Positions[^1].Tags.Count != (ExpectedCheckType == 2 ? 0 : 4) || !_accepted.Remove(code))
            {
                return 1;
            }
            Positions[^1] = Positions[^1] with { Mark = code };
            return 0;
        }

        public int FNSendUserAttribute() => IsOpen && Guid.TryParseExact(UserAttributeValue, "N", out _) ? 0 : 1;

        public void Close()
        {
            Assert.Equal(_expectedCount, Positions.Count(row => row.Mark is not null));
            IsOpen = false;
        }

        public void Cancel()
        {
            IsOpen = false;
            Positions.Clear();
        }

        private string Scan() => System.Text.Encoding.ASCII.GetString(Convert.FromHexString(BarcodeHex.Replace(" ", "")));
    }

    public sealed record MarkedDriverPosition(int Subject, decimal Quantity, decimal Total, decimal Vat, string? Mark = null)
    {
        public Dictionary<int, string> Tags { get; } = [];
    }
}
