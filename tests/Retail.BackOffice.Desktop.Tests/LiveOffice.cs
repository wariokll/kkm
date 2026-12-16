#if OFFICE_SMOKE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Reception.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

// Explicitly opt in against a new, empty localhost test database. Creates synthetic records.
public sealed class LiveOffice
{
    [Fact]
    public async Task ClerkWorksThroughQueueAndAccountantSeesItsStock()
    {
        Assert.Equal("empty-test-db", Environment.GetEnvironmentVariable("OFFICE_FIXTURE"));
        var server = "http://127.0.0.1:" + int.Parse(Environment.GetEnvironmentVariable("JournalPort")!);
        var password = Environment.GetEnvironmentVariable("RetailAdmin__Password")!;
        using var channel = GrpcChannel.ForAddress(server);
        var accounts = new Accounts.AccountsClient(channel);
        var login = await accounts.LoginAsync(new() { Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"), Password = password });
        var auth = new Metadata { { "authorization", "Bearer " + login.Token } };
        var api = new Stock.StockClient(channel);
        Assert.Empty((await api.ListWarehousesAsync(new(), auth)).Warehouses);
        static string Id() => Guid.CreateVersion7().ToString();
        var barcode = "2000000000015";
        var location = Id();
        var otherLocation = Id();
        var product = Id();
        var supplier = Id();
        var id = Id();
        var regulatedId = Id();
        var testPassword = Id();
        foreach (var role in new[] { "stock_clerk", "accountant" })
            await accounts.CreateUserAsync(new() { Login = role, Password = testPassword, Roles = { role }, SourceSystem = "test", SourceId = Id() }, auth);
        await api.AddWarehouseAsync(new() { Id = location, Name = "Основной склад", SourceSystem = "test", SourceId = Id() }, auth);
        await api.AddWarehouseAsync(new() { Id = otherLocation, Name = "Соседний склад", SourceSystem = "test", SourceId = Id() }, auth);
        await api.AddProductAsync(new() { Id = product, Name = "Чай", Barcode = barcode, SourceSystem = "test", SourceId = Id() }, auth);
        await new Commercial.CommercialClient(channel).AddCounterpartyAsync(new()
            { Id = supplier, Name = "Поставщик", Supplier = true, SourceSystem = "test", SourceId = Id() }, auth);
        var receiving = new ReceptionDesk.ReceptionDeskClient(channel);
        await receiving.SubmitInvoiceAsync(new()
        {
            Id = id, SupplierId = supplier, WarehouseId = location, SupplierDocumentNumber = "123", SupplierReference = Id(),
            Lines = { new InvoiceLine { SupplierSku = "sku", QuantityMilli = 3000, UnitCostKopecks = 2450 } }
        }, auth);
        await receiving.SubmitInvoiceAsync(new()
        {
            Id = regulatedId, SupplierId = supplier, WarehouseId = location, SupplierDocumentNumber = "124", SupplierReference = Id(),
            Lines = { new InvoiceLine { SupplierSku = "regulated", QuantityMilli = 1000, UnitCostKopecks = 2450,
                RegulatorySystems = { RegulatorySystem.Egais, RegulatorySystem.Marking, RegulatorySystem.Mercury } } }
        }, auth);
        await receiving.SubmitInvoiceAsync(new()
        {
            Id = Id(), SupplierId = supplier, WarehouseId = otherLocation, SupplierDocumentNumber = "125", SupplierReference = Id(),
            Lines = { new InvoiceLine { SupplierSku = "sku", QuantityMilli = 1000, UnitCostKopecks = 2450 } }
        }, auth);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OfficeTests).Assembly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await session.Dispatch(async () =>
        {
            var window = new OfficeWindow { Width = 940, Height = 660 };
            window.Show();
            T View<T>(string name) where T : Control => window.FindControl<T>(name)!;
            string Status() => View<TextBlock>("StatusLine").Text ?? "";
            void FlushLayout()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
            async Task Wait()
            {
                do { await Task.Delay(20, timeout.Token); } while (!View<Grid>("Body").IsEnabled);
                FlushLayout();
            }
            async Task Press(string text)
            {
                FlushLayout();
                var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                    button => button.Content?.ToString() == text && button.IsEffectivelyVisible);
                Assert.True(button.IsEffectivelyEnabled && button.Bounds.Width > 0 && button.Bounds.Height > 0,
                    text + ": " + Status());
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait();
            }
            async Task SignIn(string role)
            {
                View<TextBox>("Server").Text = server;
                View<TextBox>("Login").Text = role;
                View<TextBox>("Password").Text = testPassword;
                await Press("Войти");
                Assert.True(View<Grid>("Desk").IsVisible, Status());
            }
            void SelectWarehouse(string name)
            {
                var warehouses = View<ComboBox>("Warehouse");
                warehouses.SelectedItem = warehouses.Items.Cast<object>().Single(item => item.ToString() == name);
            }
            async Task OpenInvoice(string number)
            {
                var invoices = View<ListBox>("Invoices");
                invoices.SelectedItem = invoices.Items.Cast<object>().Single(item => item.ToString()!.StartsWith($"№ {number} "));
                await Wait();
            }
            try
            {
                await SignIn("stock_clerk");
                Assert.True(View<TabItem>("Operations").IsVisible);
                SelectWarehouse("Основной склад");
                await Press("Обновить журнал");
                View<ComboBox>("ReceptionFilter").SelectedIndex = 1;
                Assert.Equal(2, View<ListBox>("Invoices").ItemCount);
                Assert.Contains("Требуют действия: 2", View<TextBlock>("Inbox").Text);
                await Wait();
                Assert.Contains(View<ListBox>("Invoices").GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text?.Contains("Нужна проверка: ЕГАИС, Честный знак, Меркурий") == true);
                await OpenInvoice("124");
                Assert.Contains("ЕГАИС, Честный знак, Меркурий", View<TextBlock>("ReceptionNextStep").Text);
                Assert.False(View<StackPanel>("CheckActions").IsVisible);
                await OpenInvoice("123");
                Assert.Contains("сопоставьте", View<TextBlock>("ReceptionNextStep").Text);
                Assert.True(View<ListBox>("InvoiceLines").ItemCount == 1, Status());
                View<ListBox>("InvoiceLines").SelectedIndex = 0;
                View<TextBox>("Barcode").Text = barcode;
                await Wait();
                await Press("Найти");
                await Press("Сопоставить");
                Assert.Contains("сверьте", View<TextBlock>("ReceptionNextStep").Text);
                View<TextBox>("Scans").Text = barcode + ";2";
                await Wait();
                await Press("Сверить с УПД");
                Assert.False(View<Button>("AcceptButton").IsEnabled);
                View<TextBox>("Scans").Text += "\n" + barcode + ";1";
                await Wait();
                await Press("Сверить с УПД");
                await Press("Провести поступление");
                Assert.Contains(id, Status());
                Assert.Contains("Требуют действия: 1", View<TextBlock>("Inbox").Text);
                Assert.Equal(1, View<ListBox>("Invoices").ItemCount);
                SelectWarehouse("Соседний склад");
                Assert.Equal(0, View<ListBox>("Invoices").ItemCount);
                await Press("Обновить журнал");
                await OpenInvoice("125");
                Assert.Contains("№ 125", View<TextBlock>("InvoiceTitle").Text);
                await Press("Выйти");
                await SignIn("accountant");
                Assert.False(View<TabItem>("Operations").IsVisible);
                SelectWarehouse("Основной склад");
                await Press("Обновить журнал");
                View<ComboBox>("ReceptionFilter").SelectedIndex = 1;
                await OpenInvoice("124");
                Assert.False(View<StackPanel>("Mapping").IsVisible);
                Assert.False(View<StackPanel>("CheckActions").IsVisible);
                View<ComboBox>("ReceptionFilter").SelectedIndex = 0;
                await OpenInvoice("123");
                Assert.Contains("проведено", View<TextBlock>("InvoiceTitle").Text);
                Assert.False(View<StackPanel>("CheckActions").IsVisible);
                View<TabControl>("Pages").SelectedIndex = 1;
                await Wait();
                await Press("Загрузить остатки");
                Assert.True(View<ListBox>("Balances").ItemCount == 1, Status());
                await Press("Выйти");
            }
            finally { window.Close(); }
            return true;
        }, timeout.Token);
        var balance = await api.GetBalanceAsync(new() { WarehouseId = location, ProductId = product }, auth);
        Assert.Equal(3000, balance.QuantityMilli);
        Assert.Equal("pending", (await receiving.GetReceiptAsync(new() { Id = regulatedId }, auth)).Status);
        await accounts.LogoutAsync(new(), auth);
    }
}
#endif
