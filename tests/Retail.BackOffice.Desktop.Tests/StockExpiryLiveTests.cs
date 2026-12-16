#if OFFICE_SMOKE
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

public sealed class StockExpiryLiveTests
{
    [Fact]
    public async Task AccountantSeesCurrentFreeStockByOperationalDate()
    {
        Assert.Equal("empty-test-db", Environment.GetEnvironmentVariable("OFFICE_FIXTURE"));
        var legacy = Environment.GetEnvironmentVariable("OFFICE_LEGACY_EXPIRY") == "1";
        var port = int.Parse(Environment.GetEnvironmentVariable("JournalPort")!, CultureInfo.InvariantCulture);
        var endpoint = $"http://127.0.0.1:{port}";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(endpoint);
        var accounts = new Accounts.AccountsClient(channel);
        var admin = await accounts.LoginAsync(new()
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")
        }, cancellationToken: token);
        var auth = new Metadata { { "authorization", "Bearer " + admin.Token } };
        var stock = new Stock.StockClient(channel);
        try
        {
            Assert.Empty((await stock.ListWarehousesAsync(new(), auth, cancellationToken: token)).Warehouses);
            const string origin = "synthetic-stock-expiry-office";
            const string accountant = "accountant-expiry-fixture";
            var secret = Id();
            var first = Ref("Тестовый склад А");
            var other = Ref("Тестовый склад Б");
            var product = Ref("Весовой товар", "2000000000015");
            var extra = Ref("Дополнительный товар", "2000000000022");
            var unit = Id();
            await accounts.CreateUserAsync(new() { Login = accountant, Password = secret, Roles = { "accountant" },
                SourceSystem = origin, SourceId = Id() }, auth, cancellationToken: token);
            await stock.AddWarehouseAsync(first, auth, cancellationToken: token);
            await stock.AddWarehouseAsync(other, auth, cancellationToken: token);
            await stock.AddMeasurementUnitAsync(new() { Id = unit, Name = "Килограмм (тест)", Symbol = "кг",
                QuantityDecimals = 3, SourceSystem = origin, SourceId = Id() }, auth, cancellationToken: token);
            foreach (var item in new[] { product, extra })
            {
                await stock.AddProductAsync(item, auth, cancellationToken: token);
                await stock.ConfigureProductAsync(new() { ProductId = item.Id,
                    Profile = new() { UnitId = unit, QuantityKind = ProductQuantityKind.Weighted } }, auth, cancellationToken: token);
            }
            await Receive(first.Id, product.Id, 1250, "2027-01-15");
            await Receive(first.Id, product.Id, 375, "2027-01-14");
            await Receive(first.Id, product.Id, 625, "");
            await Receive(first.Id, extra.Id, 550, "");
            await Receive(other.Id, product.Id, 2110, "2027-01-18");

            var query = new GetBalanceRequest { WarehouseId = first.Id, ProductId = product.Id };
            var original = await stock.GetBalanceAsync(query, auth, cancellationToken: token);
            Assert.Equal(2250, original.QuantityMilli);
            var originalRevision = await stock.SyncStockAsync(new() { WarehouseId = first.Id }, auth, cancellationToken: token);
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OfficeTests).Assembly);
            await session.Dispatch(async () =>
            {
                var window = new OfficeWindow { Width = 940, Height = 660 };
                window.Show();
                T V<T>(string name) where T : Control => window.FindControl<T>(name)!;
                var notice = V<TextBlock>("ExpiryNotice");
                var numbers = V<StackPanel>("ExpiryValues");
                var lots = V<ListBox>("Lots");
                var date = V<DatePicker>("ExpiryDate");
                var balances = V<ListBox>("Balances");
                var body = V<Grid>("Body");
                var cutoff = new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.Zero);
                try
                {
                    V<TextBox>("Server").Text = endpoint;
                    V<TextBox>("Login").Text = accountant;
                    V<TextBox>("Password").Text = secret;
                    Click("SignIn");
                    await Until(() => V<Grid>("Desk").IsVisible && body.IsEnabled);
                    Assert.Contains("Бухгалтер", V<TextBlock>("Identity").Text);
                    Assert.False(V<TabItem>("Operations").IsVisible);
                    V<TabControl>("Pages").SelectedIndex = 1;
                    SelectWarehouse(first.Name);
                    Click("LoadStock");
                    await Until(() => balances.ItemCount == 2 && body.IsEnabled);
                    Assert.False(numbers.IsVisible);
                    Assert.Contains("Выберите товар", notice.Text);
                    Assert.Equal(DateTime.Today, date.SelectedDate!.Value.Date);
                    date.SelectedDate = cutoff;
                    SelectProduct(product.Name);
                    Assert.True(body.IsEnabled); // The background read must not lock warehouse/date/product selection.
                    Flush();
                    Assert.True(date.IsEffectivelyVisible);
                    Assert.InRange(date.Bounds.Height, 44, 80);
                    Assert.True(V<ScrollViewer>("StockExpiryPanel").Bounds.Width >= 300);
                    if (legacy)
                    {
                        await Until(() => notice.Text?.Contains("сервер не поддерживает", StringComparison.Ordinal) == true);
                        Assert.False(numbers.IsVisible);
                        Assert.Equal("", V<TextBlock>("ExpiryNotExpired").Text);
                        Click("LoadLots");
                        await Until(() => lots.ItemCount == 3 && body.IsEnabled);
                        Assert.False(numbers.IsVisible);
                    }
                    else
                    {
                        await Buckets("1,25 кг", "0,375 кг", "0,625 кг"); // The expiry date itself is included.
                        Assert.False(V<StackPanel>("ExpiryEgaisGroup").IsVisible);
                        Click("LoadLots");
                        await Until(() => lots.ItemCount == 3 && body.IsEnabled);
                        Assert.True(numbers.IsVisible);
                        date.SelectedDate = cutoff.AddDays(1);
                        Assert.False(numbers.IsVisible);
                        Assert.Equal("", V<TextBlock>("ExpiryNotExpired").Text);
                        await Buckets("0 кг", "1,625 кг", "0,625 кг");
                        Assert.Equal(3, lots.ItemCount); // Date changes affect only the free-stock classification.

                        date.SelectedDate = null;
                        Assert.False(numbers.IsVisible);
                        Assert.Contains("Укажите дату", notice.Text);
                        Assert.False(V<Button>("RefreshExpiry").IsEnabled);
                        date.SelectedDate = cutoff.AddDays(2);
                        date.SelectedDate = cutoff.AddMonths(-1);
                        await Buckets("1,625 кг", "0 кг", "0,625 кг"); // Not a historical balance.
                        date.SelectedDate = cutoff;
                        SelectProduct(extra.Name);
                        await Buckets("0 кг", "0 кг", "0,55 кг");
                        Assert.Equal(extra.Name, V<TextBlock>("ExpiryProduct").Text);

                        SelectProduct(product.Name); // Start a read for A, then switch away before dispatching its completion.
                        SelectWarehouse(other.Name);
                        Assert.Equal(0, balances.ItemCount);
                        Assert.Equal(0, lots.ItemCount);
                        Assert.False(numbers.IsVisible);
                        Assert.Contains("Выберите товар", notice.Text);
                        Click("LoadStock");
                        await Until(() => balances.ItemCount == 1 && body.IsEnabled);
                        SelectProduct(product.Name);
                        await Buckets("2,11 кг", "0 кг", "0 кг");
                        Click("RefreshExpiry");
                        await Buckets("2,11 кг", "0 кг", "0 кг");
                    }
                }
                finally { window.Close(); }
                return true;

                void Flush()
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                }

                void Click(string id)
                {
                    Flush();
                    var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible
                        && (b.Name == id || AutomationProperties.GetAutomationId(b) == id));
                    Assert.True(button.IsEffectivelyEnabled && button.Bounds.Width > 0 && button.Bounds.Height > 0, id);
                    var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
                    Assert.True(point.HasValue && new Rect(window.ClientSize).Contains(point.Value), id);
                    window.MouseDown(point!.Value, MouseButton.Left);
                    window.MouseUp(point.Value, MouseButton.Left);
                }

                void SelectWarehouse(string name)
                {
                    var picker = V<ComboBox>("Warehouse");
                    picker.SelectedItem = Assert.Single(picker.Items, choice => choice?.ToString() == name);
                }

                void SelectProduct(string name) =>
                    balances.SelectedItem = Assert.Single(balances.Items, item => item?.ToString()?.Contains(name, StringComparison.Ordinal) == true);

                async Task Until(Func<bool> done)
                {
                    using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
                    step.CancelAfter(TimeSpan.FromSeconds(12));
                    while (!done() && !step.IsCancellationRequested) await Task.Delay(20, token);
                    Flush();
                    Assert.True(done(), $"Status: {V<TextBlock>("StatusLine").Text}; expiry: {notice.Text}");
                }

                async Task Buckets(string notExpired, string expired, string undated)
                {
                    await Until(() => numbers.IsVisible);
                    Assert.Equal(notExpired, V<TextBlock>("ExpiryNotExpired").Text);
                    Assert.Equal(expired, V<TextBlock>("ExpiryExpired").Text);
                    Assert.Equal(undated, V<TextBlock>("ExpiryUndated").Text);
                }
            }, token);
            Assert.Equal(original, await stock.GetBalanceAsync(query, auth, cancellationToken: token));
            Assert.Equal(originalRevision, await stock.SyncStockAsync(new() { WarehouseId = first.Id }, auth, cancellationToken: token));

            async Task Receive(string warehouse, string sku, long qty, string expiry) =>
                await stock.PostReceiptAsync(new() { WarehouseId = warehouse, DocumentId = Id(),
                    Lines = { new ReceiptLine { ProductId = sku, QuantityMilli = qty, UnitCostKopecks = 800, ExpirationDate = expiry } } },
                    auth, cancellationToken: token);
            static string Id() => Guid.CreateVersion7().ToString();
            static AddReferenceRequest Ref(string name, string barcode = "") =>
                new() { Id = Id(), Name = name, Barcode = barcode, SourceSystem = origin, SourceId = Id() };
        }
        finally { await accounts.LogoutAsync(new(), auth, deadline: DateTime.UtcNow.AddSeconds(3)); }
    }
}
#endif
