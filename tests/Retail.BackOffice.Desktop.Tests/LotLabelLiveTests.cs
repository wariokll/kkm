#if OFFICE_SMOKE
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

public sealed class LotLabelLiveTests
{
    [Fact]
    public async Task ClerkSavesExactSelectedOrdinaryLotAndNeverPostsStock()
    {
        Assert.Equal("empty-test-db",Environment.GetEnvironmentVariable("OFFICE_FIXTURE"));
        var port = int.Parse(Environment.GetEnvironmentVariable("JournalPort")!,System.Globalization.CultureInfo.InvariantCulture);
        var endpoint = $"http://127.0.0.1:{port}";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(endpoint);
        var accounts = new Accounts.AccountsClient(channel);
        var admin = await accounts.LoginAsync(new()
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")
        },cancellationToken:token);
        var adminHeaders = Headers(admin);
        var stock = new Stock.StockClient(channel);
        Assert.Empty((await stock.ListWarehousesAsync(new(),adminHeaders,cancellationToken:token)).Warehouses);
        const string clerk = "lot-label-clerk", accountant = "lot-label-accountant", date = "2032-05-02";
        var password = Id();
        foreach (var (login,role) in new[] { (clerk,"stock_clerk"), (accountant,"accountant") })
            await accounts.CreateUserAsync(new() { Login = login, Password = password, Roles = { role } },
                adminHeaders,cancellationToken:token);
        var accountantHeaders = Headers(await accounts.LoginAsync(new() { Login = accountant, Password = password },cancellationToken:token));
        var first = Ref("Учебный склад А");
        var other = Ref("Учебный склад Б");
        var plain = Ref("Чай <тест>");
        var regulated = Ref("Маркированный тестовый товар");
        foreach (var wh in new[] { first,other }) await stock.AddWarehouseAsync(wh,adminHeaders,cancellationToken:token);
        foreach (var sku in new[] { plain,regulated }) await stock.AddProductAsync(sku,adminHeaders,cancellationToken:token);
        var unit = await stock.AddMeasurementUnitAsync(new()
        {
            Id = Id(), Name = "Учебная штука", Symbol = "шт", QuantityDecimals = 0, SourceSystem = "lot-label-fixture", SourceId = Id()
        },adminHeaders,cancellationToken:token);
        // A pre-classification lot still has no ordinary-label entitlement once the SKU is regulated.
        await Receive(first.Id,regulated.Id,1000,date);
        await stock.ConfigureProductAsync(new()
        {
            ProductId = regulated.Id, MarkingGroupId = 8,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece, RequiresMarking = true }
        },adminHeaders,cancellationToken:token);
        await Receive(first.Id,plain.Id,1200,"2032-05-01");
        var selectedReceipt = await Receive(first.Id,plain.Id,2450,date);
        await Receive(other.Id,plain.Id,3000,date);
        var before = await Balance(first.Id,plain.Id);
        var beforeOther = await Balance(other.Id,plain.Id);
        var beforeMarked = await Balance(first.Id,regulated.Id);
        var selectedLot = before.Lots.Single(lot => lot.ReceiptDocumentId == selectedReceipt).LotId;
        var markedLot = beforeMarked.Lots.Single().LotId;
        var request = new GetOrdinaryExpiryLotForLabelRequest
        {
            WarehouseId = first.Id, ProductId = plain.Id, OperationalDate = date, LotId = selectedLot
        };
        var expected = await stock.GetOrdinaryExpiryLotForLabelAsync(request,adminHeaders,cancellationToken:token);
        Assert.Equal(selectedLot,expected.Lot.LotId);
        Assert.Equal(date,expected.Lot.ExpirationDate);
        Assert.Equal(2450,expected.Lot.FreeQuantityMilli);
        await ExpectError(stock.GetOrdinaryExpiryLotForLabelAsync(request,accountantHeaders,cancellationToken:token).ResponseAsync,StatusCode.PermissionDenied);
        await ExpectError(stock.GetOrdinaryExpiryLotForLabelAsync(request,cancellationToken:token).ResponseAsync,StatusCode.Unauthenticated);
        var wrong = request.Clone(); wrong.WarehouseId = other.Id;
        await ExpectError(stock.GetOrdinaryExpiryLotForLabelAsync(wrong,adminHeaders,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        wrong = request.Clone(); wrong.LotId = markedLot;
        await ExpectError(stock.GetOrdinaryExpiryLotForLabelAsync(wrong,adminHeaders,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        wrong.ProductId = regulated.Id;
        await ExpectError(stock.GetOrdinaryExpiryLotForLabelAsync(wrong,adminHeaders,cancellationToken:token).ResponseAsync,StatusCode.FailedPrecondition);
        wrong = request.Clone(); wrong.LotId = 0;
        await ExpectError(stock.GetOrdinaryExpiryLotForLabelAsync(wrong,adminHeaders,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);

        var root = Directory.CreateTempSubdirectory("retail-ordinary-lot-label-");
        var svg = Path.Combine(root.FullName,"label.svg");
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OfficeTests).Assembly);
        try
        {
            await headless.Dispatch(async () =>
            {
                LabelResponseObserver? observer = null;
                var pickCount = 0;
                var openCount = 0;
                var tamperAfterPicker = false;
                var window = new OfficeWindow(address => new OfficeClient(address,observer = new LabelResponseObserver()),
                    name =>
                    {
                        pickCount++;
                        if (!tamperAfterPicker) Assert.EndsWith($"-{selectedLot}.svg",name);
                        if (tamperAfterPicker) observer!.Behavior = Fault.EmptyLot;
                        return Task.FromResult<LotLabelDestination?>(new(name,() =>
                        {
                            openCount++;
                            return Task.FromResult<Stream>(new FileStream(svg,FileMode.CreateNew,FileAccess.Write,FileShare.None));
                        }));
                    }) { Width = 1040, Height = 720 };
                window.Show();
                T V<T>(string name) where T : Control => window.FindControl<T>(name)!;
                var button = V<Button>("SaveLotExpiryLabel");
                var body = V<Grid>("Body");
                var status = V<TextBlock>("StatusLine");
                var stockRows = V<ListBox>("Balances");
                var lots = V<ListBox>("Lots");
                try
                {
                    await SignIn(clerk);
                    var beforeRevision = await Sync(first.Id);
                    await LoadStock();
                    Assert.False(button.IsEnabled);
                    await SelectLot(plain.Name,selectedLot,2);
                    Assert.True(button.IsEffectivelyEnabled);
                    await Press("SaveLotExpiryLabel");
                    Assert.True(File.Exists(svg),status.Text);
                    var exported = XDocument.Load(svg);
                    XNamespace ns = "http://www.w3.org/2000/svg";
                    Assert.Contains(exported.Descendants(ns+"text"),line => line.Value == expected.Lot.LotCode);
                    Assert.Contains(exported.Descendants(ns+"text"),line => line.Value == plain.Name);
                    Assert.Contains(exported.Descendants(ns+"desc"),line => line.Value.Contains(first.Id) && line.Value.Contains(plain.Id));
                    Assert.Equal(1,pickCount);
                    Assert.Equal(2,observer!.Sent.Count);
                    Assert.All(observer.Sent,value => Assert.Equal(request,value));
                    Assert.Equal(1,openCount);
                    Assert.Equal(before,await Balance(first.Id,plain.Id));
                    Assert.Equal(beforeOther,await Balance(other.Id,plain.Id));
                    Assert.Equal(beforeRevision,await Sync(first.Id));
                    Assert.Contains("/retail.inventory.v1.Stock/ResolveOrdinaryExpiryLot",observer.Calls);
                    Assert.All(observer.Calls,path => Assert.DoesNotContain("/Post",path,StringComparison.Ordinal));
                    if (Environment.GetEnvironmentVariable("OFFICE_LOT_LABEL_ARTIFACT") is { Length: > 0 } artifact)
                    {
                        File.Copy(svg,artifact,overwrite:false);
                        using var expectedFile = new StreamWriter(new FileStream(artifact+".expected.txt",FileMode.CreateNew));
                        await expectedFile.WriteAsync(expected.Lot.LotCode);
                    }

                    observer.Behavior = Fault.WrongWarehouse;
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("не подтвердил точный код",status.Text);
                    observer.Behavior = Fault.WrongStamp;
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("Нет подтверждения",status.Text);
                    observer.Behavior = Fault.EmptyLot;
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("не подтвердил точный код",status.Text);
                    observer.Behavior = Fault.Legacy;
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("Сервер не поддерживает учебные этикетки",status.Text);
                    observer.Behavior = Fault.None;
                    Assert.Equal(1,pickCount);

                    await SelectLot(regulated.Name,markedLot,1);
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("нерегулируемых партий",status.Text);
                    Assert.Equal(1,pickCount);
                    Assert.Equal(beforeMarked,await Balance(first.Id,regulated.Id));
                    await SelectLot(plain.Name,selectedLot,2);
                    await stock.PostWriteOffAsync(new()
                    {
                        DocumentId = Id(), WarehouseId = first.Id, Reason = "Учебная проверка устаревшей партии",
                        Lines = { new StockMovementLine { ProductId = plain.Id, LotId = selectedLot, QuantityMilli = 2450 } }
                    },adminHeaders,cancellationToken:token);
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("Нет подтверждения",status.Text);
                    Assert.Equal(1,pickCount);
                    Assert.Equal(1200,(await Balance(first.Id,plain.Id)).QuantityMilli);
                    await SelectLot(plain.Name,before.Lots.First(lot => lot.LotId != selectedLot).LotId,1);
                    // The save dialog can outlive a snapshot. A second invalid response must not open the file.
                    tamperAfterPicker = true;
                    await Press("SaveLotExpiryLabel");
                    Assert.Contains("не подтвердил точный код",status.Text);
                    Assert.Equal(2,pickCount);
                    Assert.Equal(1,openCount);
                    observer.Behavior = Fault.None;
                    await Press("Выйти");
                    await SignIn(accountant);
                    Assert.False(button.IsVisible);
                }
                finally { window.Close(); }
                return true;

                async Task SignIn(string user)
                {
                    V<TextBox>("Server").Text = endpoint;
                    V<TextBox>("Login").Text = user;
                    V<TextBox>("Password").Text = password;
                    await Press("SignIn");
                    Assert.True(V<Grid>("Desk").IsVisible,status.Text);
                    V<TabControl>("Pages").SelectedIndex = 1;
                    V<DatePicker>("ExpiryDate").SelectedDate = new DateTimeOffset(2032,5,2,0,0,0,TimeSpan.Zero);
                }

                async Task LoadStock()
                {
                    var wh = V<ComboBox>("Warehouse");
                    wh.SelectedItem = Assert.Single(wh.Items,item => item!.ToString() == first.Name);
                    await Press("LoadStock");
                    Assert.Equal(2,stockRows.ItemCount);
                }

                async Task SelectLot(string name,long lot,int count)
                {
                    stockRows.SelectedItem = Assert.Single(stockRows.Items,item => item!.ToString()!.Contains(name,StringComparison.Ordinal));
                    await Press("LoadLots");
                    Assert.Equal(count,lots.ItemCount);
                    lots.SelectedItem = Assert.Single(lots.Items,item => item!.ToString()!.Contains($"партия {lot}   ·",StringComparison.Ordinal));
                }

                async Task Press(string label)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var view = Assert.Single(window.GetVisualDescendants().OfType<Button>(),b => b.IsEffectivelyVisible &&
                        (b.Name == label || b.Content?.ToString() == label || AutomationProperties.GetAutomationId(b) == label));
                    Assert.True(view.IsEffectivelyEnabled,label + ": " + status.Text);
                    var point = view.TranslatePoint(new Point(view.Bounds.Width/2,view.Bounds.Height/2),window);
                    Assert.True(point.HasValue && new Rect(window.ClientSize).Contains(point.Value),label);
                    window.MouseDown(point!.Value,MouseButton.Left);
                    window.MouseUp(point.Value,MouseButton.Left);
                    using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
                    step.CancelAfter(TimeSpan.FromSeconds(12));
                    do { await Task.Delay(20,token); } while (!body.IsEnabled && !step.IsCancellationRequested);
                    Assert.True(body.IsEnabled,status.Text);
                }
            },token);
        }
        finally
        {
            root.Delete(true);
            await accounts.LogoutAsync(new(),adminHeaders,deadline:DateTime.UtcNow.AddSeconds(3));
        }

        static string Id() => Guid.CreateVersion7().ToString();
        static Metadata Headers(Session session) => new() { { "authorization","Bearer "+session.Token } };
        static AddReferenceRequest Ref(string name) =>
            new() { Id = Id(), Name = name, SourceSystem = "lot-label-fixture", SourceId = Id() };
        async Task<string> Receive(string wh,string sku,long qty,string expiry) => (await stock.PostReceiptAsync(new()
        {
            DocumentId = Id(), WarehouseId = wh,
            Lines = { new ReceiptLine { ProductId = sku, QuantityMilli = qty, ExpirationDate = expiry, UnitCostKopecks = 100 } }
        },adminHeaders,cancellationToken:token)).DocumentId;
        Task<GetBalanceReply> Balance(string warehouse,string sku) => stock.GetBalanceAsync(new()
            { WarehouseId = warehouse, ProductId = sku },adminHeaders,cancellationToken:token).ResponseAsync;
        Task<SyncStockReply> Sync(string warehouse) => stock.SyncStockAsync(new()
            { WarehouseId = warehouse },adminHeaders,cancellationToken:token).ResponseAsync;
    }

    private static async Task ExpectError(Task task,StatusCode status) =>
        Assert.Equal(status,(await Assert.ThrowsAsync<RpcException>(() => task)).StatusCode);

    private enum Fault { None, WrongWarehouse, WrongStamp, EmptyLot, Legacy }

    private sealed class LabelResponseObserver() : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        internal Fault Behavior;
        internal readonly ConcurrentQueue<GetOrdinaryExpiryLotForLabelRequest> Sent = new();
        internal readonly ConcurrentQueue<string> Calls = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls.Enqueue(request.RequestUri!.AbsolutePath);
            if (!request.RequestUri.AbsolutePath.EndsWith("/GetOrdinaryExpiryLotForLabel",StringComparison.Ordinal))
                return await base.SendAsync(request,token);
            var incoming = await request.Content!.ReadAsByteArrayAsync(token);
            Sent.Enqueue(GetOrdinaryExpiryLotForLabelRequest.Parser.ParseFrom(incoming,5,incoming.Length-5));
            if (Behavior == Fault.Legacy)
            {
                var old = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20, Content = new ByteArrayContent([]) };
                old.Content.Headers.ContentType = new("application/grpc");
                old.Headers.TryAddWithoutValidation("grpc-status","12");
                return old;
            }

            var response = await base.SendAsync(request,token);
            if (Behavior == Fault.None) return response;
            var content = response.Content;
            var bytes = await content.ReadAsByteArrayAsync(token);
            var answer = GetOrdinaryExpiryLotForLabelReply.Parser.ParseFrom(bytes,5,bytes.Length-5);
            switch (Behavior)
            {
                case Fault.WrongWarehouse: answer.WarehouseId = Guid.CreateVersion7().ToString(); break;
                case Fault.WrongStamp:
                    var original = answer.Lot.LotCode;
                    answer.Lot.LotCode = original[..5] + (original[5] == '1' ? '2' : '1') + original[6..];
                    break;
                case Fault.EmptyLot: answer.Lot.FreeQuantityMilli = 0; break;
            }
            var changed = answer.ToByteArray();
            var frame = new byte[5+changed.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1),changed.Length);
            changed.CopyTo(frame,5);
            response.Content = new ByteArrayContent(frame);
            response.Content.Headers.ContentType = content.Headers.ContentType;
            content.Dispose();
            return response;
        }
    }
}
#endif
