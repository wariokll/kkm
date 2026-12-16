#if OFFICE_SMOKE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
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
    public async Task ClerkReceivesScannedInvoiceAndAccountantSeesItsStock()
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
        var product = Id();
        var supplier = Id();
        var id = Id();
        var testPassword = Id();
        foreach (var role in new[] { "stock_clerk", "accountant" })
            await accounts.CreateUserAsync(new() { Login = role, Password = testPassword, Roles = { role }, SourceSystem = "test", SourceId = Id() }, auth);
        await api.AddWarehouseAsync(new() { Id = location, Name = "Склад", SourceSystem = "test", SourceId = Id() }, auth);
        await api.AddProductAsync(new() { Id = product, Name = "Чай", Barcode = barcode, SourceSystem = "test", SourceId = Id() }, auth);
        await new Commercial.CommercialClient(channel).AddCounterpartyAsync(new()
            { Id = supplier, Name = "Поставщик", Supplier = true, SourceSystem = "test", SourceId = Id() }, auth);
        await new ReceptionDesk.ReceptionDeskClient(channel).SubmitInvoiceAsync(new()
        {
            Id = id, SupplierId = supplier, WarehouseId = location, SupplierDocumentNumber = "123", SupplierReference = Id(),
            Lines = { new InvoiceLine { SupplierSku = "sku", QuantityMilli = 3000, UnitCostKopecks = 2450 } }
        }, auth);
        using var session = HeadlessUnitTestSession.StartNew(typeof(OfficeTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await session.Dispatch(async () =>
        {
            var window = new OfficeWindow();
            window.Show();
            T View<T>(string name) where T : Control => window.FindControl<T>(name)!;
            string Status() => View<TextBlock>("StatusLine").Text ?? "";
            async Task Wait()
            {
                do { await Task.Delay(20, timeout.Token); } while (!View<Grid>("Body").IsEnabled);
            }
            async Task Press(string text)
            {
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == text && b.IsEffectivelyVisible);
                Assert.True(button.IsEffectivelyEnabled, text + ": " + Status());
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
            try
            {
                await SignIn("stock_clerk");
                Assert.True(View<TabItem>("Operations").IsVisible);
                await Press("Обновить журнал");
                Assert.True(View<ListBox>("Invoices").ItemCount == 1, Status());
                View<ListBox>("Invoices").SelectedIndex = 0;
                await Wait();
                Assert.True(View<ListBox>("InvoiceLines").ItemCount == 1, Status());
                View<ListBox>("InvoiceLines").SelectedIndex = 0;
                View<TextBox>("Barcode").Text = barcode;
                await Wait();
                await Press("Найти");
                await Press("Сопоставить");
                View<TextBox>("Scans").Text = barcode + ";2";
                await Wait();
                await Press("Сверить с УПД");
                Assert.False(View<Button>("AcceptButton").IsEnabled);
                View<TextBox>("Scans").Text += "\n" + barcode + ";1";
                await Wait();
                await Press("Сверить с УПД");
                await Press("Провести поступление");
                Assert.Contains(id, Status());
                await Press("Выйти");
                await SignIn("accountant");
                Assert.False(View<TabItem>("Operations").IsVisible);
                await Press("Обновить журнал");
                View<ListBox>("Invoices").SelectedIndex = 0;
                await Wait();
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
        await accounts.LogoutAsync(new(), auth);
    }
}
#endif
