#if REGISTER_PIN_LIVE
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Register.Desktop;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    [Fact]
    public Task CompactCashSaleFromPinToSingleFiscalReceiptAndStockMovement() => RunCompactCashRegister(returnItem: false);

    [Fact]
    public Task CompactCashReturnRequiresManagerPinAndRestoresSingleStockUnit() => RunCompactCashRegister(returnItem: true);

    [Fact]
    public Task CompactLotPreviewNeverAcceptsPayments() => RunCompactCashRegister(returnItem: false, previewLots: true);

    private static Task RunCompactCashRegister(bool returnItem, bool previewLots = false) => Run(async (data, input, token) =>
    {
        Assert.Equal("disposable-loopback", Environment.GetEnvironmentVariable("KKM_PIN_UI_LIVE"));
        var port = int.Parse(Environment.GetEnvironmentVariable("JournalPort")!, CultureInfo.InvariantCulture);
        var endpoint = new Uri($"http://127.0.0.1:{port}");
        using var settings = new FixtureSettings(
            ("RETAIL_SERVER_ADDRESS", endpoint.AbsoluteUri), ("RETAIL_KKT_DRIVER", "emulator"),
            ("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH", null), ("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD", null),
            ("RETAIL_SQLITE_KEY_FILE", null), ("RETAIL_UTM_CONNECTION", null), ("RETAIL_AGE_GROUPS", null),
            ("RETAIL_REGISTER_LOT_PREVIEW_LAB", null));
        using var channel = GrpcChannel.ForAddress(endpoint);
        var accounts = new Accounts.AccountsClient(channel);
        var admin = await accounts.LoginAsync(new()
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")
        }, cancellationToken: token);
        var auth = new Metadata { { "authorization", "Bearer " + admin.Token } };
        var stock = new Stock.StockClient(channel);
        var commercial = new Commercial.CommercialClient(channel);
        const string fixture = "synthetic-touch-cash";
        const string alias = "Тестовый кассир";
        const string barcode = "2000000000015";
        const string pin = "08237";
        const long priceKopecks = 725;
        var soldQuantity = returnItem ? 2 : 1;
        var cashKopecks = 1000L * soldQuantity;
        const string managerAlias = "Тестовый менеджер";
        const string managerPin = "001457";
        static string NewId() => Guid.CreateVersion7().ToString();
        static AddReferenceRequest Reference(string name) => new() { Id = NewId(), Name = name, SourceSystem = fixture, SourceId = NewId() };

        try
        {
            // Refuse to seed an existing retail dataset; the runner starts a fresh, isolated DB for this test.
            Assert.Empty((await stock.ListWarehousesAsync(new(), auth, cancellationToken: token)).Warehouses);
            var warehouse = Reference("Тестовый склад");
            var other = previewLots ? Reference("Другой склад") : null;
            var product = Reference("Тестовый товар без маркировки");
            product.Barcode = barcode;
            var priceType = Reference("Тестовая розница");
            var vat = new VatRate
            {
                Id = NewId(), Code = "TEST-NOVAT", Name = "Тест без НДС", SourceSystem = fixture,
                SourceId = NewId(), Treatment = VatTreatment.WithoutVat, EffectiveFrom = "2000-01-01"
            };
            await stock.AddWarehouseAsync(warehouse, auth, cancellationToken: token);
            if (other is not null)
            {
                await stock.AddWarehouseAsync(other, auth, cancellationToken: token);
                Environment.SetEnvironmentVariable("RETAIL_REGISTER_LOT_PREVIEW_LAB", $"{warehouse.Id}=scan,{other.Id}=manual");
            }
            await stock.AddProductAsync(product, auth, cancellationToken: token);
            await commercial.AddPriceTypeAsync(priceType, auth, cancellationToken: token);
            await commercial.AddVatRateAsync(vat, auth, cancellationToken: token);
            await commercial.SetProductPriceAsync(new ProductPrice
            {
                Id = NewId(), ProductId = product.Id, PriceTypeId = priceType.Id, SourceSystem = fixture,
                SourceId = NewId(), VatCode = vat.Code, AmountKopecks = priceKopecks, IncludesVat = true,
                EffectiveFrom = "2000-01-01"
            }, auth, cancellationToken: token);
            var supplyId = NewId();
            await stock.PostReceiptAsync(new()
            {
                DocumentId = supplyId, WarehouseId = warehouse.Id,
                Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 3000, UnitCostKopecks = 340 } }
            }, auth, cancellationToken: token);
            if (other is not null)
                await stock.PostReceiptAsync(new()
                {
                    DocumentId = NewId(), WarehouseId = other.Id,
                    Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 2500, UnitCostKopecks = 340 } }
                }, auth, cancellationToken: token);
            var balance = new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = product.Id };
            Assert.Equal(3000, (await stock.GetBalanceAsync(balance, auth, cancellationToken: token)).QuantityMilli);

            async Task<User> MakeEmployee(string role, string employeeAlias, string employeePin)
            {
                var user = await accounts.CreateUserAsync(new()
                {
                    Login = $"touch-{role}-fixture", Password = NewId(), Roles = { role }, SourceSystem = fixture, SourceId = NewId()
                }, auth, cancellationToken: token);
                await accounts.SetRegisterPinAsync(new() { UserId = user.Id, Pin = employeePin, DisplayName = employeeAlias },
                    auth, cancellationToken: token);
                return user;
            }
            var employee = await MakeEmployee("cashier", alias, pin);
            var manager = returnItem ? await MakeEmployee("manager", managerAlias, managerPin) : null;
            var cachePath = Path.Combine(data, "stock-cache.db");
            var terminalId = new StockCache(cachePath).GetRegisterId();
            var provisioning = await accounts.ProvisionRegisterTerminalAsync(new() { RegisterId = terminalId.ToString() }, auth, cancellationToken: token);
            using var terminalSettings = new FixtureSettings(("RETAIL_REGISTER_TERMINAL_KEY", provisioning.TerminalKey));

            var window = new StockWindow { Width = 800, Height = 600 };
            window.Show();
            try
            {
                var pane = window.FindControl<RegisterLoginPane>("SignInPanel")!;
                var picker = pane.FindControl<ComboBox>("EmployeePicker")!;
                await WaitFor(() => picker.ItemCount == 1 && picker.IsEffectivelyEnabled, token);
                var choice = Assert.IsType<PinEmployee>(picker.Items[0]);
                Assert.Equal(employee.Id, choice.Id);
                Assert.Equal(alias, choice.DisplayName);
                await SelectLiveEmployee(window, input, picker, choice, token);
                Digits(window, input, pin);
                Assert.Equal(new string('●', pin.Length), Find<TextBlock>(window, "PinReadout").Text);
                Tap(window, input, "SignIn");
                var catalog = window.FindControl<ListBox>("StockResults")!;
                await WaitFor(() => catalog.IsEffectivelyVisible && catalog.ItemCount == 1, token);
                Assert.Equal(alias, Find<TextBlock>(window, "SignedInUser").Text);
                Assert.Equal(800, window.ClientSize.Width);
                Assert.Equal(600, window.ClientSize.Height);
                Assert.Contains("эмулятор", Find<TextBlock>(window, "FiscalModeLabel").Text);
                var warehouses = window.FindControl<ComboBox>("WarehousePicker")!;
                if (other is not null)
                {
                    warehouses.SelectedItem = warehouses.Items.OfType<Warehouse>().Single(item => item.Id == warehouse.Id);
                    await WaitForCashFixtureRefresh(window, token);
                }

                input.Tap(Find<TabItem>(window, "RegisterOperationsTab"));
                await WaitFor(() => window.FindControl<Button>("OpenShiftButton")!.IsEffectivelyVisible, token);
                Tap(window, input, "OpenShift");
                await WaitFor(() => window.FindControl<Button>("CloseShiftButton")!.IsEffectivelyEnabled, token);
                input.Tap(Find<TabItem>(window, "RegisterCheckoutTab"));
                var basket = window.FindControl<ListBox>("BasketResults")!;
                await WaitFor(() => basket.IsEffectivelyVisible, token);
                var pad = await OpenNumber(window, input, "StockSearch", token);
                Digits(pad, input, barcode);
                Tap(pad, input, "RegisterNumber.Apply");
                await WaitFor(() => Find<TextBox>(window, "StockSearch").Text == barcode, token);
                Assert.Equal(0, basket.ItemCount);
                if (returnItem)
                {
                    // Sell two and return just one; restoring the whole sale must fail the checks below.
                    await EnterFixtureNumber(window, input, "AddQuantity", "2", token, clear: true);
                    await WaitFor(() => Find<TextBox>(window, "AddQuantity").Text == "2", token);
                }
                Tap(window, input, "AddProduct");
                if (other is not null)
                {
                    await WaitFor(() => basket.ItemCount == 1, token);
                    await ExerciseLotPreview(window, input, cachePath, stock, auth, warehouse.Id, other.Id, product.Id, barcode, token);
                    Tap(window, input, "SignOut");
                    await WaitFor(() => pane.IsEffectivelyVisible && picker.IsEffectivelyEnabled && picker.ItemCount == 1, token);
                    return;
                }
                Assert.False(window.FindControl<Button>("LotPreviewAction")!.IsVisible);
                await WaitFor(() => basket.ItemCount == 1 && window.FindControl<Button>("TakeCash")!.IsEffectivelyEnabled, token);
                var cashText = (cashKopecks / 100).ToString(CultureInfo.InvariantCulture);
                await EnterFixtureNumber(window, input, "CashReceived", cashText, token);
                await WaitFor(() => Find<TextBox>(window, "CashReceived").Text == cashText, token);
                // Applying either number is not approval to sell. Cash is accepted only via its own touch target.
                Assert.Equal(1, basket.ItemCount);
                Assert.Equal(0L, ReadCashSaleCount(cachePath));
                Tap(window, input, "TakeCash");
                var status = window.FindControl<TextBlock>("BasketMessage")!;
                await WaitFor(() => basket.ItemCount == 0 && status.Text?.Contains("Сдача", StringComparison.Ordinal) == true, token);
                // Wait for the production fiscal queue and server synchronization, not only the UI success message.
                var paid = await ReadSingleEmulatorReceiptAfterAck(data, cachePath, originalId: null, token);
                Assert.Equal(terminalId, paid.RegisterId);
                Assert.Equal(employee.Id, paid.CashierId);
                Assert.Equal(warehouse.Id, paid.WarehouseId);
                Assert.Equal(priceKopecks * soldQuantity, paid.TotalKopecks);
                Assert.Equal(cashKopecks, paid.CashReceivedKopecks);
                Assert.Equal(cashKopecks - paid.TotalKopecks, paid.ChangeKopecks);
                Assert.NotNull(paid.ShiftId);
                Assert.Null(paid.OriginalReceiptId);
                var line = Assert.Single(paid.Lines);
                Assert.Equal(product.Id, line.Product.Id);
                Assert.Equal(1000L * soldQuantity, line.QuantityMilli);

                var posted = await stock.GetDocumentAsync(new() { DocumentId = paid.Id.ToString() }, auth, cancellationToken: token);
                Assert.Equal(InventoryDocumentKind.Sale, posted.Kind);
                Assert.Equal(InventoryDocumentStatus.Posted, posted.Status);
                var remaining = await stock.GetBalanceAsync(balance, auth, cancellationToken: token);
                Assert.Equal(3000 - line.QuantityMilli, remaining.QuantityMilli);
                var lot = Assert.Single(remaining.Lots);
                Assert.Equal(supplyId, lot.ReceiptDocumentId);
                Assert.Equal(remaining.QuantityMilli, lot.QuantityMilli);
                await WaitForCashFixtureRefresh(window, token);
                if (manager is not null)
                {
                    await ExerciseCashReturn(window, input, data, cachePath, paid, lot, balance, stock, auth, manager,
                        managerAlias, managerPin, priceKopecks, token);
                }
                Tap(window, input, "SignOut");
                await WaitFor(() => pane.IsEffectivelyVisible && picker.IsEffectivelyEnabled && picker.ItemCount == 1, token);
            }
            finally { window.Close(); }
        }
        finally { await accounts.LogoutAsync(new(), auth, cancellationToken: token); }
    });

    private static async Task ExerciseLotPreview(StockWindow window, TouchInput input, string cachePath,
        Stock.StockClient stock, Metadata auth, string warehouse, string other, string product, string barcode, CancellationToken token)
    {
        var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var available = await stock.ListOrdinaryExpiryLotsAsync(new()
        {
            WarehouseId = warehouse, ProductId = product, OperationalDate = date, InteractionMode = LotExpiryInteractionMode.ManualSelection
        }, auth, cancellationToken: token);
        var scanLot = Assert.Single(available.Lots);
        var otherStock = new GetBalanceRequest { WarehouseId = other, ProductId = product };
        var otherLot = Assert.Single((await stock.GetBalanceAsync(otherStock, auth, cancellationToken: token)).Lots);
        var action = window.FindControl<Button>("LotPreviewAction")!;
        var cash = window.FindControl<Button>("TakeCash")!;
        var card = window.FindControl<Button>("TakeCard")!;
        Assert.False(cash.IsEffectivelyEnabled);
        Assert.False(card.IsEffectivelyEnabled);
        Tap(window, input, "LotPreviewAction");
        var dialog = await CashFixtureDialog<Window>(window, token);
        var scanner = Find<TextBox>(dialog, "LotCode");
        input.Tap(scanner);
        dialog.KeyTextInput(scanLot.LotCode);
        Assert.Equal(scanLot.LotCode, scanner.Text);
        Tap(dialog, input, "LotQuery");
        await WaitFor(() => Find<Button>(dialog, "LotApply").IsEffectivelyEnabled, token);
        Tap(dialog, input, "LotApply");
        await WaitFor(() => action.Content?.ToString()?.Contains($"№{scanLot.LotId}", StringComparison.Ordinal) == true, token);
        Assert.False(cash.IsEffectivelyEnabled);
        Assert.False(card.IsEffectivelyEnabled);
        Assert.Equal(0L, ReadCashSaleCount(cachePath));
        await EnterFixtureNumber(window, input, "BasketQuantity", "2", token, clear: true);
        await WaitFor(() => window.FindControl<TextBox>("BasketQuantity")!.Text == "2", token);
        Assert.False(action.IsEnabled);
        Tap(window, input, "SetBasketQuantity");
        await WaitFor(() => action.IsEnabled && action.Content?.ToString()?.Contains("Сканировать", StringComparison.Ordinal) == true, token);
        var clear = TapAndOpenConfirmation();
        var confirmation = await clear;
        Tap(confirmation, input, "ConfirmTouchAction");
        var picker = window.FindControl<ComboBox>("WarehousePicker")!;
        await WaitFor(() => picker.IsEffectivelyEnabled, token);
        picker.SelectedItem = picker.Items.OfType<Warehouse>().Single(item => item.Id == other);
        await WaitForCashFixtureRefresh(window, token);
        await EnterFixtureNumber(window, input, "StockSearch", barcode, token);
        await WaitFor(() => Find<TextBox>(window, "StockSearch").Text == barcode, token);
        Tap(window, input, "AddProduct");
        await WaitFor(() => action.IsEnabled && action.Content?.ToString()?.Contains("Выбрать", StringComparison.Ordinal) == true, token);
        Tap(window, input, "LotPreviewAction");
        dialog = await CashFixtureDialog<Window>(window, token);
        Tap(dialog, input, "LotQuery");
        var rows = Find<ListBox>(dialog, "LotCandidates");
        await WaitFor(() => rows.ItemCount == 1, token);
        Flush();
        input.Tap(Assert.IsType<ListBoxItem>(rows.ContainerFromIndex(0)));
        Tap(dialog, input, "LotApply");
        await WaitFor(() => action.Content?.ToString()?.Contains($"№{otherLot.LotId}", StringComparison.Ordinal) == true, token);
        Assert.False(cash.IsEffectivelyEnabled);
        Assert.False(card.IsEffectivelyEnabled);
        Assert.Equal(0L, ReadCashSaleCount(cachePath));
        Assert.Equal(3000, (await stock.GetBalanceAsync(new() { WarehouseId = warehouse, ProductId = product }, auth, cancellationToken: token)).QuantityMilli);
        Assert.Equal(2500, (await stock.GetBalanceAsync(otherStock, auth, cancellationToken: token)).QuantityMilli);

        Task<Window> TapAndOpenConfirmation()
        {
            Tap(window, input, "ClearBasket");
            return CashFixtureDialog<Window>(window, token);
        }
    }

    private static async Task ExerciseCashReturn(StockWindow window, TouchInput input, string data, string cachePath,
        CashReceipt paid, StockLot lot, GetBalanceRequest balance, Stock.StockClient stock, Metadata auth, User manager,
        string managerAlias, string managerPin, long unitPrice, CancellationToken token)
    {
        var device = new CashFiscalEmulator(Path.Combine(data, "fiscal-emulator.db"));
        var cashier = new FiscalOperator(Guid.Parse(paid.CashierId), paid.CashierLogin);
        var shift = paid.ShiftId!.Value;

        async Task AssertNoRefundYet()
        {
            Assert.Equal(1, ReadCashSaleCount(cachePath));
            var observed = await stock.GetBalanceAsync(balance, auth, cancellationToken: token);
            Assert.Equal(lot.QuantityMilli, observed.QuantityMilli);
            Assert.Equal(lot, Assert.Single(observed.Lots));
            var report = await device.ReadXReportAsync(shift, cashier, token);
            Assert.Equal(1, report.SaleCount);
            Assert.Equal(0, report.Returns!.Count);
            Assert.Equal(paid.TotalKopecks, report.Drawer.BalanceKopecks);
        }

        input.Tap(Find<TabItem>(window, "RegisterOperationsTab"));
        await WaitFor(() => window.FindControl<Button>("OpenReturnButton")!.IsEffectivelyVisible, token);
        Tap(window, input, "OpenReturn");
        var dialog = await CashFixtureDialog<CashReturnWindow>(window, token);
        Tap(dialog, input, "OpenReturnReceiptPad");
        var hex = await CashFixtureDialog<Window>(dialog, token);
        var suffix = paid.Id.ToString("N")[^12..];
        foreach (var character in suffix.ToUpperInvariant())
            Tap(hex, input, (char.IsAsciiDigit(character) ? "Pin" : "Hex") + character);
        Tap(hex, input, "UseReturnReceiptNumber");
        await WaitFor(() => Find<TextBox>(dialog, "OriginalReturnReceipt").Text == suffix, token);
        var lines = Find<ListBox>(dialog, "ReturnLines");
        Assert.Equal(0, lines.ItemCount); // Typing the number must not seek or stage a return.
        Tap(dialog, input, "FindReturnReceipt");
        await WaitFor(() => lines.ItemCount == 1, token);
        Flush();
        input.Tap(Assert.IsType<ListBoxItem>(lines.ContainerFromIndex(0)));
        await EnterFixtureNumber(dialog, input, "ReturnQuantity", "1", token);
        await WaitFor(() => Find<TextBox>(dialog, "ReturnQuantity").Text == "1", token);
        Assert.False(Find<Button>(dialog, "SaveReturn").IsEffectivelyEnabled);
        Tap(dialog, input, "SetReturnQuantity");
        Assert.Contains("7,25 ₽", Find<TextBlock>(dialog, "RefundTotal").Text);

        async Task<ManagerPinWindow> EnterManagerConfirmation()
        {
            Tap(dialog, input, "SaveReturn");
            var confirm = await CashFixtureDialog<Window>(dialog, token);
            Tap(confirm, input, "ConfirmTouchAction");
            var pinWindow = await CashFixtureDialog<ManagerPinWindow>(dialog, token);
            var picker = pinWindow.FindControl<RegisterLoginPane>("ManagerLoginPane")!.FindControl<ComboBox>("EmployeePicker")!;
            await WaitFor(() => picker.ItemCount == 1 && picker.IsEffectivelyEnabled, token);
            var choice = Assert.IsType<PinEmployee>(picker.Items[0]);
            Assert.Equal(manager.Id, choice.Id);
            Assert.Equal(managerAlias, choice.DisplayName);
            Assert.NotEqual(paid.CashierId, choice.Id);
            await SelectLiveEmployee(pinWindow, input, picker, choice, token);
            Digits(pinWindow, input, managerPin);
            Assert.Equal(new string('●', managerPin.Length), Find<TextBlock>(pinWindow, "PinReadout").Text);
            return pinWindow;
        }

        var approvalDialog = await EnterManagerConfirmation();
        await AssertNoRefundYet(); // Even with the correct digits on screen there is no implicit authorization.
        Tap(approvalDialog, input, "CloseManagerPin");
        var returnStatus = dialog.FindControl<TextBlock>("ReturnMessage")!;
        await WaitFor(() => dialog.IsEffectivelyEnabled && returnStatus.Text == "Возврат не подтверждён менеджером.", token);
        await AssertNoRefundYet(); // Cancelling approval leaves the confirmed sale and its stock intact.

        // A manager can approve while the register cannot yet pay. Closing the window here
        // must not lose the accepted request or turn a retry into another reservation.
        await device.MoveCashAsync(Guid.CreateVersion7(), shift, cashier, FiscalCashMovementKind.Withdrawal, paid.TotalKopecks, token);
        approvalDialog = await EnterManagerConfirmation();
        Tap(approvalDialog, input, "SignIn");
        await WaitFor(() => dialog.IsEffectivelyEnabled && returnStatus.Text?.Contains("недостаточно наличных") == true, token);
        Assert.Equal(0, (await device.ReadXReportAsync(shift, cashier, token)).Returns!.Count);
        const string pendingSql = "SELECT receipt_id FROM pending_cash_return_approval WHERE original_id=$receipt;";
        var originalOperation = Assert.IsType<string>(ReadCashFixtureRow(cachePath, pendingSql, paid.Id));
        Tap(dialog, input, "CloseReturn");
        await WaitFor(() => !dialog.IsVisible, token);
        await device.MoveCashAsync(Guid.CreateVersion7(), shift, cashier, FiscalCashMovementKind.Deposit, paid.TotalKopecks, token);
        await WaitFor(() => window.FindControl<Button>("OpenReturnButton")!.IsEffectivelyEnabled, token);
        Tap(window, input, "OpenReturn");
        dialog = await CashFixtureDialog<CashReturnWindow>(window, token);
        Assert.Contains(originalOperation, dialog.FindControl<TextBlock>("ReturnMessage")!.Text);
        Assert.False(dialog.FindControl<Button>("SetReturnQuantity")!.IsEffectivelyVisible);
        approvalDialog = await EnterManagerConfirmation();
        Tap(approvalDialog, input, "SignIn");
        await WaitFor(() => !dialog.IsVisible, token);
        var refund = await ReadSingleEmulatorReceiptAfterAck(data, cachePath, paid.Id, token);
        Assert.Equal(originalOperation, refund.Id.ToString());
        Assert.Null(ReadCashFixtureRow(cachePath, pendingSql, paid.Id));
        Assert.Equal(paid.Id, refund.OriginalReceiptId);
        Assert.Equal(paid.RegisterId, refund.RegisterId);
        Assert.Equal(paid.CashierId, refund.CashierId);
        Assert.Equal(shift, refund.ShiftId);
        Assert.Equal(unitPrice, refund.CashTotalKopecks);
        var returnedLine = Assert.Single(refund.Lines);
        Assert.Equal(balance.ProductId, returnedLine.Product.Id);
        Assert.Equal(1000, returnedLine.QuantityMilli);
        var approval = RegisterReturnApproval.Parser.ParseFrom(Assert.IsType<byte[]>(ReadCashFixtureRow(cachePath,
            "SELECT approval FROM cash_return_approval WHERE receipt_id = $receipt;", refund.Id)));
        Assert.Equal(manager.Id, approval.ManagerId);
        Assert.Equal(paid.CashierId, approval.CashierId);
        Assert.Equal(refund.Id.ToString(), approval.Receipt.ReceiptId);

        var posted = await stock.GetDocumentAsync(new() { DocumentId = refund.Id.ToString() }, auth, cancellationToken: token);
        Assert.Equal(InventoryDocumentKind.CustomerReturn, posted.Kind);
        Assert.Equal(InventoryDocumentStatus.Posted, posted.Status);
        Assert.Equal(paid.Id.ToString(), posted.ReturnOfDocumentId);
        var restored = await stock.GetBalanceAsync(balance, auth, cancellationToken: token);
        Assert.Equal(lot.QuantityMilli + 1000, restored.QuantityMilli);
        var restoredLot = lot.Clone();
        restoredLot.QuantityMilli += 1000;
        Assert.Equal(restoredLot, Assert.Single(restored.Lots));
        var finalReport = await device.ReadXReportAsync(shift, cashier, token);
        Assert.Equal(1, finalReport.SaleCount);
        Assert.Equal(1, finalReport.Returns!.Count);
        Assert.Equal(unitPrice, finalReport.Returns.TotalKopecks);
        Assert.Equal(paid.TotalKopecks - unitPrice, finalReport.Drawer.BalanceKopecks);

        var payout = window.FindControl<Button>("ConfirmRefundButton")!;
        await WaitFor(() => payout.IsEffectivelyVisible && payout.IsEffectivelyEnabled, token);
        const string payoutQuery = "SELECT refund_paid_at FROM cash_sale WHERE receipt_id = $receipt;";
        Assert.Equal(DBNull.Value, ReadCashFixtureRow(cachePath, payoutQuery, refund.Id));
        Tap(window, input, "ConfirmRefund");
        var confirmPayout = await CashFixtureDialog<Window>(window, token);
        Assert.Equal(DBNull.Value, ReadCashFixtureRow(cachePath, payoutQuery, refund.Id));
        Tap(confirmPayout, input, "ConfirmTouchAction");
        await WaitFor(() => !payout.IsVisible, token);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(ReadCashFixtureRow(cachePath, payoutQuery, refund.Id))));
        Assert.Equal(2, ReadCashSaleCount(cachePath));
        await WaitForCashFixtureRefresh(window, token);
    }

    private static async Task<T> CashFixtureDialog<T>(Window owner, CancellationToken token) where T : Window
    {
        await WaitFor(() => owner.OwnedWindows.OfType<T>().Any(child => child.IsVisible), token);
        return Assert.Single(owner.OwnedWindows.OfType<T>(), child => child.IsVisible);
    }

    private static async Task EnterFixtureNumber(Window owner, TouchInput input, string field, string digits,
        CancellationToken token, bool clear = false)
    {
        var pad = await OpenNumber(owner, input, field, token);
        if (clear) Tap(pad, input, "PinClear");
        Digits(pad, input, digits);
        Tap(pad, input, "RegisterNumber.Apply");
    }

    private static Task WaitForCashFixtureRefresh(Window window, CancellationToken token) =>
        WaitFor(() => window.FindControl<TextBlock>("Message")!.Text?
            .StartsWith("Каталог и остатки обновлены", StringComparison.Ordinal) == true, token);

    private static SqliteConnection OpenCashFixture(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        connection.Open();
        return connection;
    }

    private static long ReadCashSaleCount(string cachePath)
    {
        using var cache = OpenCashFixture(cachePath);
        using var command = cache.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM cash_sale;";
        return (long)command.ExecuteScalar()!;
    }

    private static object? ReadCashFixtureRow(string path, string sql, Guid? receiptId)
    {
        using var connection = OpenCashFixture(path);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$receipt", (object?)receiptId?.ToString() ?? DBNull.Value);
        return command.ExecuteScalar();
    }

    private static async Task<CashReceipt> ReadSingleEmulatorReceiptAfterAck(string data, string cachePath,
        Guid? originalId, CancellationToken token)
    {
        object? id = null;
        await WaitFor(() => (id = ReadCashFixtureRow(cachePath, """
            SELECT receipt_id FROM cash_sale WHERE journal_sequence IS NOT NULL AND return_of IS $receipt;
            """, originalId)) is string, token);
        Assert.Equal(originalId is null ? 1 : 2, ReadCashSaleCount(cachePath));
        using var fiscal = OpenCashFixture(Path.Combine(data, "fiscal-emulator.db"));
        using var query = fiscal.CreateCommand();
        query.CommandText = "SELECT receipt_id, document_number, payload FROM fiscal_emulator_sale WHERE return_of IS $original;";
        query.Parameters.AddWithValue("$original", (object?)originalId?.ToString() ?? DBNull.Value);
        using var reader = query.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(id, reader.GetString(0));
        Assert.True(reader.GetInt64(1) > 0);
        var receipt = JsonSerializer.Deserialize<CashReceipt>(reader.GetFieldValue<byte[]>(2));
        Assert.NotNull(receipt);
        Assert.Equal(id, receipt.Id.ToString());
        Assert.False(reader.Read(), "The fiscal emulator issued more than one matching document.");
        return receipt;
    }
}
#endif
