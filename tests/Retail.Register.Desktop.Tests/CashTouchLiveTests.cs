#if REGISTER_PIN_LIVE
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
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
    public Task CompactCashSaleFromPinToSingleFiscalReceiptAndStockMovement() => Run(async (data, input, token) =>
    {
        Assert.Equal("disposable-loopback", Environment.GetEnvironmentVariable("KKM_PIN_UI_LIVE"));
        var port = int.Parse(Environment.GetEnvironmentVariable("JournalPort")!, CultureInfo.InvariantCulture);
        var endpoint = new Uri($"http://127.0.0.1:{port}");
        using var settings = new FixtureSettings(
            ("RETAIL_SERVER_ADDRESS", endpoint.AbsoluteUri), ("RETAIL_KKT_DRIVER", "emulator"),
            ("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH", null), ("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD", null),
            ("RETAIL_SQLITE_KEY_FILE", null), ("RETAIL_UTM_CONNECTION", null), ("RETAIL_AGE_GROUPS", null));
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
        const long cashKopecks = 1000;
        static string NewId() => Guid.CreateVersion7().ToString();
        static AddReferenceRequest Reference(string name) => new() { Id = NewId(), Name = name, SourceSystem = fixture, SourceId = NewId() };

        try
        {
            // Refuse to seed an existing retail dataset; the runner starts a fresh, isolated DB for this test.
            Assert.Empty((await stock.ListWarehousesAsync(new(), auth, cancellationToken: token)).Warehouses);
            var warehouse = Reference("Тестовый склад");
            var product = Reference("Тестовый товар без маркировки");
            product.Barcode = barcode;
            var priceType = Reference("Тестовая розница");
            var vat = new VatRate
            {
                Id = NewId(), Code = "TEST-NOVAT", Name = "Тест без НДС", SourceSystem = fixture,
                SourceId = NewId(), Treatment = VatTreatment.WithoutVat, EffectiveFrom = "2000-01-01"
            };
            await stock.AddWarehouseAsync(warehouse, auth, cancellationToken: token);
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
            var balance = new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = product.Id };
            Assert.Equal(3000, (await stock.GetBalanceAsync(balance, auth, cancellationToken: token)).QuantityMilli);

            var employee = await accounts.CreateUserAsync(new()
            {
                Login = "touch-cashier-fixture", Password = NewId(), Roles = { "cashier" }, SourceSystem = fixture, SourceId = NewId()
            }, auth, cancellationToken: token);
            await accounts.SetRegisterPinAsync(new() { UserId = employee.Id, Pin = pin, DisplayName = alias }, auth, cancellationToken: token);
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
                Tap(window, input, "AddProduct");
                await WaitFor(() => basket.ItemCount == 1 && window.FindControl<Button>("TakeCash")!.IsEffectivelyEnabled, token);
                pad = await OpenNumber(window, input, "CashReceived", token);
                Digits(pad, input, "10");
                Tap(pad, input, "RegisterNumber.Apply");
                await WaitFor(() => Find<TextBox>(window, "CashReceived").Text == "10", token);
                // Applying either number is not approval to sell. Cash is accepted only via its own touch target.
                Assert.Equal(1, basket.ItemCount);
                Assert.Equal(0L, ReadCashSaleCount(cachePath));
                Tap(window, input, "TakeCash");
                var status = window.FindControl<TextBlock>("BasketMessage")!;
                await WaitFor(() => basket.ItemCount == 0 && status.Text?.Contains("Сдача", StringComparison.Ordinal) == true, token);
                // Wait for the production fiscal queue and server synchronization, not only the UI success message.
                var paid = await ReadSingleEmulatorSaleAfterAck(data, cachePath, token);
                Assert.Equal(terminalId, paid.RegisterId);
                Assert.Equal(employee.Id, paid.CashierId);
                Assert.Equal(warehouse.Id, paid.WarehouseId);
                Assert.Equal(priceKopecks, paid.TotalKopecks);
                Assert.Equal(cashKopecks, paid.CashReceivedKopecks);
                Assert.Equal(cashKopecks - priceKopecks, paid.ChangeKopecks);
                Assert.NotNull(paid.ShiftId);
                Assert.Null(paid.OriginalReceiptId);
                var line = Assert.Single(paid.Lines);
                Assert.Equal(product.Id, line.Product.Id);
                Assert.Equal(1000, line.QuantityMilli);

                var posted = await stock.GetDocumentAsync(new() { DocumentId = paid.Id.ToString() }, auth, cancellationToken: token);
                Assert.Equal(InventoryDocumentKind.Sale, posted.Kind);
                Assert.Equal(InventoryDocumentStatus.Posted, posted.Status);
                var remaining = await stock.GetBalanceAsync(balance, auth, cancellationToken: token);
                Assert.Equal(2000, remaining.QuantityMilli);
                var lot = Assert.Single(remaining.Lots);
                Assert.Equal(supplyId, lot.ReceiptDocumentId);
                Assert.Equal(2000, lot.QuantityMilli);
                await WaitFor(() => window.FindControl<TextBlock>("Message")!.Text?
                    .StartsWith("Каталог и остатки обновлены", StringComparison.Ordinal) == true, token);
                Tap(window, input, "SignOut");
                await WaitFor(() => pane.IsEffectivelyVisible && picker.IsEffectivelyEnabled && picker.ItemCount == 1, token);
            }
            finally { window.Close(); }
        }
        finally { await accounts.LogoutAsync(new(), auth, cancellationToken: token); }
    });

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

    private static async Task<CashReceipt> ReadSingleEmulatorSaleAfterAck(string data, string cachePath, CancellationToken token)
    {
        object? id = null;
        await WaitFor(() =>
        {
            using var cache = OpenCashFixture(cachePath);
            using var command = cache.CreateCommand();
            command.CommandText = "SELECT receipt_id FROM cash_sale WHERE journal_sequence IS NOT NULL;";
            id = command.ExecuteScalar();
            return id is string;
        }, token);
        Assert.Equal(1, ReadCashSaleCount(cachePath));
        using var fiscal = OpenCashFixture(Path.Combine(data, "fiscal-emulator.db"));
        using var query = fiscal.CreateCommand();
        query.CommandText = "SELECT receipt_id, document_number, payload FROM fiscal_emulator_sale;";
        using var reader = query.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(id, reader.GetString(0));
        Assert.True(reader.GetInt64(1) > 0);
        var receipt = JsonSerializer.Deserialize<CashReceipt>(reader.GetFieldValue<byte[]>(2));
        Assert.NotNull(receipt);
        Assert.Equal(id, receipt.Id.ToString());
        Assert.False(reader.Read(), "The fiscal emulator issued more than one sale receipt.");
        return receipt;
    }
}
#endif
