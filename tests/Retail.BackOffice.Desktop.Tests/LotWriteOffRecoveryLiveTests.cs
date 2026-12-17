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
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Xunit;

#pragma warning disable CA1416 // These disposable fixtures are gated on Linux before creating files.

namespace Retail.BackOffice.Desktop.Tests;

public sealed class LotWriteOffRecoveryLiveTests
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
        const string otherClerk = "lot-fixture-other-clerk";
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
        var directory = Directory.CreateTempSubdirectory("kkm-writeoff-recovery-").FullName;
        if (!OperatingSystem.IsLinux()) throw new NotSupportedException("The private recovery fixture requires Linux.");
        File.SetUnixFileMode(directory,UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var pendingPath = Path.Combine(directory,LotWriteOffRecoveryStore.PendingName);
        try
        {
            await CreateEmployee(otherClerk,"stock_clerk");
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
                var scope = await stock.CheckLotWriteOffRecoveryAsync(new(),clerkAuth,cancellationToken:token);
                var exact = Exact(product.Id,bLot.LotId,750);
                var stale = new RecoverableLotWriteOffRequest
                {
                    Format = LotWriteOffRecoveryItem.Format, InventoryEpoch = scope.InventoryEpoch,
                    UninterruptedInstance = scope.UninterruptedInstance, EmployeeId = login.User.Id,
                    LotCode = $"LOT1:22222222333333334444444455555555:{bLot.LotId}", WriteOff = exact.ToByteString()
                };
                var wrongBirth = await Assert.ThrowsAsync<RpcException>(() =>
                    stock.PostRecoverableLotWriteOffAsync(stale,clerkAuth,cancellationToken:token).ResponseAsync);
                Assert.Equal(StatusCode.Aborted,wrongBirth.StatusCode);
                var auditOnly = new CheckLotWriteOffRecoveryRequest
                {
                    DocumentId = exact.DocumentId,ExpectedInventoryEpoch = scope.InventoryEpoch,
                    ExactRequestSha256 = ByteString.CopyFrom(System.Security.Cryptography.SHA256.HashData(stale.ToByteArray()))
                };
                var missing = await stock.CheckLotWriteOffRecoveryAsync(auditOnly,clerkAuth,cancellationToken:token);
                Assert.Equal(LotWriteOffRecoveryOutcome.Missing,missing.Outcome);
                Assert.False(missing.MayRetryExactRequest); // Same live server refused this UUID once and did not release its fence.
                Assert.Equal(initial,await Balance(location.Id,product.Id));
                auditOnly.ExpectedInventoryEpoch = Id();
                var wrongEpoch = await Assert.ThrowsAsync<RpcException>(() =>
                    stock.CheckLotWriteOffRecoveryAsync(auditOnly,clerkAuth,cancellationToken:token).ResponseAsync);
                Assert.Equal(StatusCode.Aborted,wrongEpoch.StatusCode);
            }
            finally { await accounts.LogoutAsync(new(), clerkAuth, cancellationToken: token); }

            LostResponse? transport = null;
            var dispatcher = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OfficeTests).Assembly);
            await dispatcher.Dispatch(async () =>
            {
                RecoveryFault nextFault = RecoveryFault.None;
                OfficeWindow NewWindow()
                {
                    var value = new OfficeWindow(address => new OfficeClient(address,transport = new LostResponse(nextFault)),
                        recoveryDirectory:directory) { Width = 940, Height = 660 };
                    value.Show();
                    return value;
                }
                var window = NewWindow();
                T V<T>(Window root, string name) where T : Control => root.FindControl<T>(name)!;
                TextBlock status() => V<TextBlock>(window, "StatusLine");
                ListBox lots() => V<ListBox>(window, "Lots");
                ListBox balances() => V<ListBox>(window, "Balances");
                Grid body() => V<Grid>(window, "Body");
                Button start() => V<Button>(window, "StartLotWriteOff");
                try
                {
                    await SignIn(clerk);
                    Assert.True(start().IsVisible);
                    Assert.False(start().IsEnabled);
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
                    Assert.False(V<Button>(form,"PostLotWriteOff").IsVisible);
                    Assert.True(File.Exists(pendingPath));
                    var stored = File.ReadAllBytes(pendingPath);
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,File.GetUnixFileMode(pendingPath));
                    var packet = Assert.Single(transport.Sent);
                    Assert.Equal(0,packet[0]); // Uncompressed single unary gRPC message.
                    var envelope = RecoverableLotWriteOffRequest.Parser.ParseFrom(packet[5..]);
                    var request = PostWriteOffRequest.Parser.ParseFrom(envelope.WriteOff);
                    Assert.Equal(id, request.DocumentId);
                    Assert.Equal(location.Id, request.WarehouseId);
                    Assert.Equal(cause, request.Reason);
                    Assert.Equal(new StockMovementLine { ProductId = product.Id, LotId = bLot.LotId, QuantityMilli = 750 },
                        Assert.Single(request.Lines));
                    Click(form, "CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body().IsEnabled);
                    Assert.Equal(id, V<TextBox>(window, "DocumentId").Text);
                    await Restart(otherClerk);
                    await VerifyNoExposure();
                    await Restart(clerk,address:endpoint.Replace("127.0.0.1","localhost"));
                    await VerifyNoExposure();
                    await Restart(clerk,RecoveryFault.OtherInventory);
                    await VerifyNoExposure();
                    await Restart(clerk,RecoveryFault.Legacy);
                    await VerifyNoExposure();

                    await Restart(clerk);
                    Assert.Contains("отложенное",start().Content?.ToString());
                    Assert.Empty(transport!.Sent);
                    await LoadStock(otherLocation.Name,1);
                    form = await Open();
                    Assert.Contains(location.Name,V<TextBlock>(form,"TargetInfo").Text);
                    Assert.Equal(id,V<TextBox>(form,"LotWriteOffId").Text);
                    Assert.False(V<Button>(form,"PostLotWriteOff").IsVisible);
                    Assert.Empty(transport.Sent);
                    Click(form,"CheckLotWriteOff");
                    await Until(() => !form.IsVisible && body().IsEnabled);
                    Assert.Contains("повторного движения нет",status().Text);
                    Assert.Empty(transport.Sent);
                    Assert.False(File.Exists(pendingPath));
                    Assert.Equal(revision,await stock.SyncStockAsync(new() { WarehouseId = location.Id },auth,cancellationToken:token));
                    Assert.Equal(once,await Balance(location.Id,product.Id));

                    async Task VerifyNoExposure()
                    {
                        Assert.True(start().IsEnabled);
                        Click(window,"StartLotWriteOff");
                        await Until(() => body().IsEnabled);
                        Assert.DoesNotContain(window.OwnedWindows,w => w is RecoverableLotWriteOffWindow && w.IsVisible);
                        Assert.DoesNotContain(id,status().Text);
                        Assert.Empty(transport!.Sent);
                        Assert.Equal(stored,File.ReadAllBytes(pendingPath));
                    }

                    // Without a server post, a manual retry in the same open form is safe.
                    await LoadStock(location.Name,3);
                    await LoadLots(product.Name,bLot.LotId,2);
                    var retried = await Open();
                    V<TextBox>(retried,"LotWriteOffQuantity").Text = "0,25";
                    V<TextBox>(retried,"LotWriteOffReason").Text = cause;
                    Click(retried,"ReviewLotWriteOff");
                    var repeatId = V<TextBox>(retried,"LotWriteOffId").Text!;
                    transport.DropBefore = 1;
                    Click(retried,"PostLotWriteOff");
                    await Until(() => V<TextBlock>(retried,"LotWriteOffStatus").Text!.Contains("Результат не подтверждён"));
                    Assert.Single(transport.Sent);
                    Assert.Equal(once,await Balance(location.Id,product.Id));
                    Assert.False(V<Button>(retried,"PostLotWriteOff").IsVisible);
                    Click(retried,"CheckLotWriteOff");
                    await Until(() => V<Button>(retried,"PostLotWriteOff").IsVisible);
                    Assert.Single(transport.Sent);
                    Click(retried,"PostLotWriteOff");
                    await Until(() => !retried.IsVisible && body().IsEnabled);
                    var attempts = transport.Sent.ToArray();
                    Assert.Equal(2,attempts.Length);
                    Assert.Equal(attempts[0],attempts[1]);
                    Assert.Equal(repeatId,V<TextBox>(window,"DocumentId").Text);
                    Assert.False(File.Exists(pendingPath));
                    Assert.Equal(4750,(await Balance(location.Id,product.Id)).QuantityMilli);
                    await stock.ReverseDocumentAsync(new() { DocumentId = Id(),ReversesDocumentId = repeatId },auth,cancellationToken:token);
                    var restoredClerk = await accounts.LoginAsync(new() { Login = clerk,Password = password },cancellationToken:token);
                    var restoredAuth = Auth(restoredClerk.Token);
                    var repeatedEnvelope = RecoverableLotWriteOffRequest.Parser.ParseFrom(attempts[1][5..]);
                    try
                    {
                        var exactReversalCheck = await stock.CheckLotWriteOffRecoveryAsync(new()
                        {
                            DocumentId = repeatId,ExpectedInventoryEpoch = repeatedEnvelope.InventoryEpoch,
                            ExactRequestSha256 = ByteString.CopyFrom(System.Security.Cryptography.SHA256.HashData(attempts[1][5..]))
                        },restoredAuth,cancellationToken:token);
                        Assert.Equal(LotWriteOffRecoveryOutcome.Reversed,exactReversalCheck.Outcome);
                    }
                    finally { await accounts.LogoutAsync(new(),restoredAuth,cancellationToken:token); }
                    Assert.Equal(once,await Balance(location.Id,product.Id));
                    transport.Sent.Clear();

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
                    await Until(() => !form.IsVisible && body().IsEnabled);

                    await LoadLots(marked.Name, markedLot.LotId, 1);
                    form = await Open();
                    Assert.Contains("специализированная операция", V<TextBlock>(form, "LotWriteOffStatus").Text);
                    Assert.False(V<Button>(form, "ReviewLotWriteOff").IsVisible);
                    Assert.Single(transport.Sent);
                    Assert.Equal(markedLot, Assert.Single((await Balance(location.Id, marked.Id)).Lots));
                    Click(form, "CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body().IsEnabled);

                    await LoadStock(location.Name,3);
                    await LoadLots(product.Name,bLot.LotId,2);
                    form = await Open();
                    V<TextBox>(form,"LotWriteOffQuantity").Text = "0,25";
                    V<TextBox>(form,"LotWriteOffReason").Text = cause;
                    Click(form,"ReviewLotWriteOff");
                    transport.DropBefore = 1;
                    Click(form,"PostLotWriteOff");
                    await Until(() => V<TextBlock>(form,"LotWriteOffStatus").Text!.Contains("Результат не подтверждён"));
                    Assert.True(File.Exists(pendingPath));
                    Click(form,"CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body().IsEnabled);
                    await Restart(clerk,RecoveryFault.ChangedInstance);
                    form = await Open();
                    Click(form,"CheckLotWriteOff");
                    await Until(() => V<TextBlock>(form,"LotWriteOffStatus").Text!.Contains("Новое списание заблокировано"));
                    Assert.Empty(transport!.Sent);
                    Assert.True(File.Exists(pendingPath));
                    Assert.False(V<Button>(form,"PostLotWriteOff").IsVisible);
                    Click(form,"CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body().IsEnabled);
                    await Restart(clerk);
                    form = await Open();
                    Click(form,"CheckLotWriteOff");
                    await Until(() => V<TextBlock>(form,"LotWriteOffStatus").Text!.Contains("Новое списание заблокировано"));
                    Assert.Empty(transport!.Sent);
                    Assert.True(File.Exists(pendingPath));
                    Click(form,"CloseLotWriteOff");
                    await Until(() => !form.IsVisible && body().IsEnabled);

                    Click(window, "Выйти");
                    await Until(() => V<StackPanel>(window, "LoginPanel").IsVisible && body().IsEnabled);
                    await SignIn(accountant);
                    await LoadStock(location.Name, 3);
                    await LoadLots(product.Name, bLot.LotId, 2);
                    Assert.False(start().IsVisible);
                    Assert.False(V<TabItem>(window, "Operations").IsVisible);
                    Assert.Empty(transport!.Sent);
                    Assert.Equal(once, await Balance(location.Id, product.Id));
                    Assert.Equal(otherBefore, await Balance(otherLocation.Id, product.Id));
                }
                finally { transport?.Release.TrySetResult(true); window.Close(); }
                return true;

                async Task Restart(string user,RecoveryFault fault = RecoveryFault.None,string? address = null)
                {
                    var previous = window;
                    previous.Close();
                    await Until(() => !previous.IsVisible);
                    nextFault = fault;
                    window = NewWindow();
                    await SignIn(user,address);
                }

                async Task SignIn(string user,string? address = null)
                {
                    V<TextBox>(window, "Server").Text = address ?? endpoint;
                    V<TextBox>(window, "Login").Text = user;
                    V<TextBox>(window, "Password").Text = password;
                    Click(window, "SignIn");
                    await Until(() => V<Grid>(window, "Desk").IsVisible && body().IsEnabled);
                    V<TabControl>(window, "Pages").SelectedIndex = 1;
                }

                async Task LoadStock(string warehouse, int rows)
                {
                    var warehouses = V<ComboBox>(window, "Warehouse");
                    warehouses.SelectedItem = Assert.Single(warehouses.Items, item => item?.ToString() == warehouse);
                    Click(window, "LoadStock");
                    await Until(() => balances().ItemCount == rows && body().IsEnabled);
                }

                async Task LoadLots(string sku, long lot, int rows)
                {
                    balances().SelectedItem = Assert.Single(balances().Items, item => item!.ToString()!.Contains(sku, StringComparison.Ordinal));
                    Click(window, "LoadLots");
                    await Until(() => lots().ItemCount == rows && body().IsEnabled);
                    lots().SelectedItem = Assert.Single(lots().Items, item => item!.ToString()!.Contains($"партия {lot}   ·", StringComparison.Ordinal));
                }

                async Task<RecoverableLotWriteOffWindow> Open()
                {
                    Click(window, "StartLotWriteOff");
                    await Until(() => window.OwnedWindows.OfType<RecoverableLotWriteOffWindow>().Any(child => child.IsVisible));
                    return Assert.Single(window.OwnedWindows.OfType<RecoverableLotWriteOffWindow>(), child => child.IsVisible);
                }

                async Task Until(Func<bool> done)
                {
                    using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
                    step.CancelAfter(TimeSpan.FromSeconds(12));
                    while (!done() && !step.IsCancellationRequested) await Task.Delay(20, token);
                    Assert.True(done(), status().Text);
                }
            }, token);
        }
        finally
        {
            await accounts.LogoutAsync(new(),auth,deadline:DateTime.UtcNow.AddSeconds(3));
            Directory.Delete(directory,recursive:true);
        }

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

    private enum RecoveryFault { None, OtherInventory, Legacy, ChangedInstance }

    private sealed class LostResponse(RecoveryFault fault) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        internal int DropNext;
        internal int DropBefore;
        internal readonly ConcurrentQueue<byte[]> Sent = new();
        internal readonly TaskCompletionSource<string> Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/retail.inventory.v1.Stock/CheckLotWriteOffRecovery" && fault != RecoveryFault.None)
            {
                if (fault == RecoveryFault.Legacy)
                {
                    var old = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]), Version = new(2,0) };
                    old.Content.Headers.ContentType = new("application/grpc");
                    old.Headers.TryAddWithoutValidation("grpc-status","12");
                    return old;
                }
                using var actual = await base.SendAsync(request,token);
                var framed = await actual.Content.ReadAsByteArrayAsync(token);
                var reply = LotWriteOffRecoveryReply.Parser.ParseFrom(framed[5..]);
                if (fault == RecoveryFault.OtherInventory) reply.InventoryEpoch = "00000000-0000-4000-8000-000000000123";
                else reply.UninterruptedInstance = new('a',64);
                var content = reply.ToByteArray();
                var bytes = new byte[5+content.Length];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1),content.Length);
                content.CopyTo(bytes,5);
                var changed = new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(bytes), Version = new(2,0) };
                changed.Content.Headers.ContentType = new("application/grpc");
                changed.TrailingHeaders.TryAddWithoutValidation("grpc-status","0");
                return changed;
            }
            if (path != "/retail.inventory.v1.Stock/PostRecoverableLotWriteOff") return await base.SendAsync(request,token);
            Sent.Enqueue(await request.Content!.ReadAsByteArrayAsync(token));
            if (Interlocked.Exchange(ref DropBefore,0) != 0) throw new HttpRequestException("Lost before transmission.");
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
