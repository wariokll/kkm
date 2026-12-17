#if OFFICE_SMOKE
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

public sealed class LotWriteOffLiveTests
{
    [Fact]
    public async Task ClerkWritesOffOnlySelectedLotAndCanRecoverLostReply()
    {
        Assert.Equal("empty-test-db", Environment.GetEnvironmentVariable("OFFICE_FIXTURE"));
        var port = int.Parse(Environment.GetEnvironmentVariable("JournalPort")!, CultureInfo.InvariantCulture);
        var endpoint = $"http://127.0.0.1:{port}";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(endpoint);
        var accounts = new Accounts.AccountsClient(channel);
        var admin = await accounts.LoginAsync(new()
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")
        }, cancellationToken: token);
        Metadata Auth(string value) => new() { { "authorization", "Bearer " + value } };
        var auth = Auth(admin.Token);
        var stock = new Stock.StockClient(channel);
        const string clerk = "lot-fixture-clerk";
        const string accountant = "lot-fixture-accountant";
        const string fixture = "synthetic-lot-writeoff-office";
        var password = Id();
        var location = Reference("Тестовый склад А");
        var otherLocation = Reference("Тестовый склад Б");
        var product = Reference("Тестовый весовой товар", "2000000000015");
        var marked = Reference("Тестовый маркированный товар", "2000000000022");
        var racing = Reference("Тестовый товар для гонки", "2000000000039");
        const string cause = "Тест: подтверждено ответственным";
        Assert.Empty((await stock.ListWarehousesAsync(new(), auth, cancellationToken: token)).Warehouses);
        try
        {
            await CreateEmployee(clerk, "stock_clerk");
            await CreateEmployee(accountant, "accountant");
            await stock.AddWarehouseAsync(location, auth, cancellationToken: token);
            await stock.AddWarehouseAsync(otherLocation, auth, cancellationToken: token);
            var kg = await AddUnit("Тестовый килограмм", "кг", 2);
            var piece = await AddUnit("Тестовая штука", "шт.", 0);
            await AddProduct(product, kg, ProductQuantityKind.Weighted);
            await AddProduct(racing, kg, ProductQuantityKind.Weighted);
            var a = await Receive(location.Id, product.Id, 3500, "2099-01-15");
            var b = await Receive(location.Id, product.Id, 2250, "2001-01-15");
            await Receive(otherLocation.Id, product.Id, 5000, "2099-01-15");
            // Real legacy lot shape: an ordinary lot received before this SKU was classified as marked.
            // Neither UI nor RPC may allow a write-off merely because the old lot has no package trace.
            await stock.AddProductAsync(marked, auth, cancellationToken: token);
            await Receive(location.Id, marked.Id, 2000, "2001-01-15");
            await stock.ConfigureProductAsync(new()
            {
                ProductId = marked.Id, MarkingGroupId = 8, Profile = new() { UnitId = piece, QuantityKind = ProductQuantityKind.Piece }
            }, auth, cancellationToken: token);
            await Receive(location.Id, racing.Id, 2000, "2001-01-15");
            var initial = await Balance(location.Id, product.Id);
            var otherBefore = await Balance(otherLocation.Id, product.Id);
            var aLot = Assert.Single(initial.Lots, l => l.ReceiptDocumentId == a);
            var bLot = Assert.Single(initial.Lots, l => l.ReceiptDocumentId == b);
            Assert.True(aLot.LotId < bLot.LotId); // FIFO would choose A; the UI selects B, despite B being expired.
            var markedLot = Assert.Single((await Balance(location.Id, marked.Id)).Lots);
            var racingLot = Assert.Single((await Balance(location.Id, racing.Id)).Lots);

            var login = await accounts.LoginAsync(new() { Login = clerk, Password = password }, cancellationToken: token);
            var clerkAuth = Auth(login.Token);
            try
            {
                var rejection = await Assert.ThrowsAsync<RpcException>(() => stock.PostWriteOffAsync(
                    Exact(marked.Id, markedLot.LotId, 1000), clerkAuth, cancellationToken: token).ResponseAsync);
                Assert.Equal(StatusCode.FailedPrecondition, rejection.StatusCode);
                Assert.Contains("GIS MT", rejection.Status.Detail);
            }
            finally { await accounts.LogoutAsync(new(), clerkAuth, cancellationToken: token); }

            LostResponse? transport = null;
            var dispatcher = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OfficeTests).Assembly);
            await dispatcher.Dispatch(async () =>
            {
                var window = new OfficeWindow(address => new OfficeClient(address, transport = new LostResponse())) { Width = 940, Height = 660 };
                window.Show();
                T V<T>(Window root, string name) where T : Control => root.FindControl<T>(name)!;
                var status = V<TextBlock>(window, "StatusLine");
                var lots = V<ListBox>(window, "Lots");
                var balances = V<ListBox>(window, "Balances");
                var body = V<Grid>(window, "Body");
                var start = V<Button>(window, "StartLotWriteOff");
                try
                {
                    await SignIn(clerk);
                    Assert.True(start.IsVisible);
                    Assert.False(start.IsEnabled);
                    await LoadStock(location.Name, 3);
                    await LoadLots(product.Name, bLot.LotId, 2);
                    var form = await Open();
                    Assert.Contains(location.Name, V<TextBlock>(form, "TargetInfo").Text);
                    Assert.Contains($"Партия №{bLot.LotId}", V<TextBlock>(form, "TargetInfo").Text);
                    var quantity = V<TextBox>(form, "LotWriteOffQuantity");
                    var reason = V<TextBox>(form, "LotWriteOffReason");
                    var banner = V<TextBlock>(form, "LotWriteOffStatus");
                    quantity.Text = "0,755";
                    reason.Text = cause;
                    Click(form, "ReviewLotWriteOff");
                    Assert.Contains("2 знаков", banner.Text);
                    Assert.Empty(transport!.Sent);
                    quantity.Text = "0,75";
                    reason.Text = "  ";
                    Click(form, "ReviewLotWriteOff");
                    Assert.Contains("Укажите причину", banner.Text);
                    reason.Text = cause;
                    Click(form, "ReviewLotWriteOff");
                    var id = V<TextBox>(form, "LotWriteOffId").Text!;
                    Assert.True(Guid.TryParseExact(id, "D", out _));
                    Assert.Contains(cause, V<TextBlock>(form, "SnapshotInfo").Text);
                    Assert.Empty(transport.Sent);
                    Assert.Equal(initial, await Balance(location.Id, product.Id));
                    transport.DropNext = 1;
                    var confirm = V<Button>(form, "PostLotWriteOff");
                    Click(form, "PostLotWriteOff");
                    Assert.False(confirm.IsEnabled);
                    // A second queued activation must not cause another call while the first is in flight.
                    confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("0", await transport.Committed.Task.WaitAsync(token));
                    Assert.Single(transport.Sent);
                    var once = await Balance(location.Id, product.Id);
                    Assert.Equal(5000, once.QuantityMilli);
                    Assert.Equal(aLot, Assert.Single(once.Lots, lot => lot.LotId == aLot.LotId));
                    var expectedB = bLot.Clone(); expectedB.QuantityMilli = 1500;
                    Assert.Equal(expectedB, Assert.Single(once.Lots, lot => lot.LotId == bLot.LotId));
                    Assert.Equal(otherBefore, await Balance(otherLocation.Id, product.Id));
                    var revision = await stock.SyncStockAsync(new() { WarehouseId = location.Id }, auth, cancellationToken: token);
                    transport.Release.TrySetResult(true);
                    await Until(() => banner.Text?.Contains("Результат не подтверждён", StringComparison.Ordinal) == true);
                    Assert.False(V<StackPanel>(form, "LotWriteOffInput").IsVisible);
                    Assert.False(V<Button>(form, "EditLotWriteOff").IsVisible);
                    Assert.Equal(id, V<TextBox>(form, "LotWriteOffId").Text);
                    Click(form, "CheckLotWriteOff");
                    await Until(() => banner.Text?.Contains("списание проведено", StringComparison.Ordinal) == true);
                    Assert.Single(transport.Sent);
                    Click(form, "CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body.IsEnabled);
                    Assert.Equal(id, V<TextBox>(window, "DocumentId").Text);
                    Assert.Contains("не подтверждён", status.Text);
                    await LoadStock(otherLocation.Name, 1);
                    Assert.Contains("отложенное", start.Content?.ToString());
                    form = await Open();
                    Assert.Contains(location.Name, V<TextBlock>(form, "TargetInfo").Text); // Reopen while another warehouse is selected.
                    Assert.Equal(id, V<TextBox>(form, "LotWriteOffId").Text);
                    Click(form, "PostLotWriteOff");
                    await Until(() => !form.IsVisible && body.IsEnabled);
                    Assert.Contains("повторного движения нет", status.Text);
                    var packets = transport.Sent.ToArray();
                    Assert.Equal(2, packets.Length);
                    Assert.Equal(packets[0], packets[1]);
                    Assert.Equal(0, packets[0][0]); // Uncompressed single unary gRPC message.
                    var request = PostWriteOffRequest.Parser.ParseFrom(packets[0][5..]);
                    Assert.Equal(id, request.DocumentId);
                    Assert.Equal(location.Id, request.WarehouseId);
                    Assert.Equal(cause, request.Reason);
                    Assert.Equal(new StockMovementLine { ProductId = product.Id, LotId = bLot.LotId, QuantityMilli = 750 },
                        Assert.Single(request.Lines));
                    Assert.Equal(revision, await stock.SyncStockAsync(new() { WarehouseId = location.Id }, auth, cancellationToken: token));
                    Assert.Equal(once, await Balance(location.Id, product.Id));

                    await LoadStock(location.Name, 3);
                    await LoadLots(racing.Name, racingLot.LotId, 1);
                    form = await Open();
                    V<TextBox>(form, "LotWriteOffQuantity").Text = "1,25";
                    V<TextBox>(form, "LotWriteOffReason").Text = cause;
                    Click(form, "ReviewLotWriteOff");
                    var rejectedId = V<TextBox>(form, "LotWriteOffId").Text!;
                    await stock.PostWriteOffAsync(Exact(racing.Id, racingLot.LotId, 1000), auth, cancellationToken: token);
                    Click(form, "PostLotWriteOff");
                    await Until(() => V<StackPanel>(form, "LotWriteOffInput").IsVisible);
                    Assert.Contains("Сервер отклонил списание", V<TextBlock>(form, "LotWriteOffStatus").Text);
                    Assert.Equal("1,25", V<TextBox>(form, "LotWriteOffQuantity").Text);
                    Assert.Equal(cause, V<TextBox>(form, "LotWriteOffReason").Text);
                    Assert.Equal(1000, (await Balance(location.Id, racing.Id)).QuantityMilli);
                    var notPosted = await Assert.ThrowsAsync<RpcException>(() => stock.GetDocumentAsync(
                        new() { DocumentId = rejectedId }, auth, cancellationToken: token).ResponseAsync);
                    Assert.Equal(StatusCode.NotFound, notPosted.StatusCode);
                    Click(form, "CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body.IsEnabled);

                    await LoadLots(marked.Name, markedLot.LotId, 1);
                    form = await Open();
                    Assert.Contains("специализированная операция", V<TextBlock>(form, "LotWriteOffStatus").Text);
                    Assert.False(V<Button>(form, "ReviewLotWriteOff").IsVisible);
                    Assert.Equal(3, transport.Sent.Count);
                    Assert.Equal(markedLot, Assert.Single((await Balance(location.Id, marked.Id)).Lots));
                    Click(form, "CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body.IsEnabled);

                    Click(window, "Выйти");
                    await Until(() => V<StackPanel>(window, "LoginPanel").IsVisible && body.IsEnabled);
                    await SignIn(accountant);
                    await LoadStock(location.Name, 3);
                    await LoadLots(product.Name, bLot.LotId, 2);
                    Assert.False(start.IsVisible);
                    Assert.False(V<TabItem>(window, "Operations").IsVisible);
                    Assert.Empty(transport!.Sent);
                    Assert.Equal(once, await Balance(location.Id, product.Id));
                    Assert.Equal(otherBefore, await Balance(otherLocation.Id, product.Id));
                }
                finally { transport?.Release.TrySetResult(true); window.Close(); }
                return true;

                async Task SignIn(string user)
                {
                    V<TextBox>(window, "Server").Text = endpoint;
                    V<TextBox>(window, "Login").Text = user;
                    V<TextBox>(window, "Password").Text = password;
                    Click(window, "SignIn");
                    await Until(() => V<Grid>(window, "Desk").IsVisible && body.IsEnabled);
                    V<TabControl>(window, "Pages").SelectedIndex = 1;
                }

                async Task LoadStock(string warehouse, int rows)
                {
                    var warehouses = V<ComboBox>(window, "Warehouse");
                    warehouses.SelectedItem = Assert.Single(warehouses.Items, item => item?.ToString() == warehouse);
                    Click(window, "LoadStock");
                    await Until(() => balances.ItemCount == rows && body.IsEnabled);
                }

                async Task LoadLots(string sku, long lot, int rows)
                {
                    balances.SelectedItem = Assert.Single(balances.Items, item => item!.ToString()!.Contains(sku, StringComparison.Ordinal));
                    Click(window, "LoadLots");
                    await Until(() => lots.ItemCount == rows && body.IsEnabled);
                    lots.SelectedItem = Assert.Single(lots.Items, item => item!.ToString()!.Contains($"партия {lot}   ·", StringComparison.Ordinal));
                }

                async Task<LotWriteOffWindow> Open()
                {
                    Click(window, "StartLotWriteOff");
                    await Until(() => window.OwnedWindows.OfType<LotWriteOffWindow>().Any(child => child.IsVisible));
                    return Assert.Single(window.OwnedWindows.OfType<LotWriteOffWindow>(), child => child.IsVisible);
                }

                async Task Until(Func<bool> done)
                {
                    using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
                    step.CancelAfter(TimeSpan.FromSeconds(12));
                    while (!done() && !step.IsCancellationRequested) await Task.Delay(20, token);
                    Assert.True(done(), status.Text);
                }
            }, token);
        }
        finally { await accounts.LogoutAsync(new(), auth, deadline: DateTime.UtcNow.AddSeconds(3)); }

        static string Id() => Guid.CreateVersion7().ToString();
        static AddReferenceRequest Reference(string name, string barcode = "") =>
            new() { Id = Id(), Name = name, Barcode = barcode, SourceSystem = fixture, SourceId = Id() };
        async Task CreateEmployee(string user, string role) => await accounts.CreateUserAsync(new()
        {
            Login = user, Roles = { role }, Password = password, SourceSystem = fixture, SourceId = Id()
        }, auth, cancellationToken: token);
        async Task<string> AddUnit(string name, string symbol, int decimals) => (await stock.AddMeasurementUnitAsync(new()
        {
            Id = Id(), Name = name, Symbol = symbol, QuantityDecimals = decimals, SourceSystem = fixture, SourceId = Id()
        }, auth, cancellationToken: token)).Id;
        async Task AddProduct(AddReferenceRequest request, string unit, ProductQuantityKind kind)
        {
            await stock.AddProductAsync(request, auth, cancellationToken: token);
            var configure = new ConfigureProductRequest { ProductId = request.Id, Profile = new() { UnitId = unit, QuantityKind = kind } };
            await stock.ConfigureProductAsync(configure, auth, cancellationToken: token);
        }
        async Task<string> Receive(string warehouse, string sku, long qty, string expiry) => (await stock.PostReceiptAsync(new()
        {
            DocumentId = Id(), WarehouseId = warehouse, Lines = { new ReceiptLine
            { ProductId = sku, QuantityMilli = qty, ExpirationDate = expiry, UnitCostKopecks = 100 } }
        }, auth, cancellationToken: token)).DocumentId;
        Task<GetBalanceReply> Balance(string warehouse, string sku) => stock.GetBalanceAsync(new()
            { WarehouseId = warehouse, ProductId = sku }, auth, cancellationToken: token).ResponseAsync;
        PostWriteOffRequest Exact(string sku, long lot, long qty) => new()
        {
            DocumentId = Id(), WarehouseId = location.Id, Reason = "Синтетическая контрольная операция",
            Lines = { new StockMovementLine { ProductId = sku, LotId = lot, QuantityMilli = qty } }
        };
    }

    private static void Click(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible &&
            (b.Name == name || b.Content?.ToString() == name || AutomationProperties.GetAutomationId(b) == name));
        Assert.True(button.IsEffectivelyEnabled && button.Bounds.Width > 0 && button.Bounds.Height > 0, name);
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.True(point.HasValue && new Rect(window.ClientSize).Contains(point.Value), name);
        window.MouseDown(point!.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
    }

    private sealed class LostResponse() : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        internal int DropNext;
        internal readonly ConcurrentQueue<byte[]> Sent = new();
        internal readonly TaskCompletionSource<string> Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath != "/retail.inventory.v1.Stock/PostWriteOff")
                return await base.SendAsync(request, token);
            Sent.Enqueue(await request.Content!.ReadAsByteArrayAsync(token));
            if (Interlocked.Exchange(ref DropNext, 0) == 0) return await base.SendAsync(request, token);
            using var response = await base.SendAsync(request, token);
            var body = await response.Content.ReadAsByteArrayAsync(token);
            // Buffer the real server reply through its trailer so the test knows the transaction committed.
            Committed.TrySetResult(response.StatusCode == HttpStatusCode.OK && body.Length > 0
                && response.TrailingHeaders.TryGetValues("grpc-status", out var status) ? status.Single() : "no success trailer");
            await Release.Task.WaitAsync(token);
            throw new HttpRequestException("Synthetic lost acknowledgement after a real loopback commit.");
        }
    }
}
#endif
