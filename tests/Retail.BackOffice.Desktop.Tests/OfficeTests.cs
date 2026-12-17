using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Retail.Inventory.V1;
using Retail.Reception.V1;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Retail.BackOffice.Desktop.Tests.OfficeTests))]

namespace Retail.BackOffice.Desktop.Tests;

public class OfficeTests
{
    [Fact]
    public void RoleCheckRejectsRegistersAndCombinesPersonalRoles()
    {
        Assert.Equal(new(false, false), OfficeRights.For(["cashier", "manager"]));
        Assert.Equal(new(false, true), OfficeRights.For(["accountant"]));
        Assert.Equal(new(true, false), OfficeRights.For(["stock_clerk"]));
        Assert.Equal(new(true, true), OfficeRights.For(["accountant", "stock_clerk"]));
        Assert.Equal(new(true, true), OfficeRights.For(["admin"]));
    }

    [Theory]
    [InlineData("http://server.internal")]
    [InlineData("https://user:password@server")]
    [InlineData("https://example.test/other")]
    [InlineData("file:///home/")]
    public void RejectsUnsafeServer(string endpoint) =>
        Assert.Throws<FormatException>(() => OfficeClient.ValidateEndpoint(endpoint));

    [Fact]
    public void CountUsesExactUnitsAndSnapshot()
    {
        var input = new DraftInput(Operation.Count, "warehouse", "", "", "", "00123456;1,001;45,05;2027-01-21\n00123457\t0");
        var doc = new Draft(input);
        var scan = Scan.Read(input.Rows, input.Kind);
        Assert.Equal("00123456", scan[0].Barcode);
        var snapshot = new InventorySnapshot { CacheEpoch = "db1", Revision = 14, Balance = new() { QuantityMilli = 951 } };
        doc.Add(scan[0], new() { Id = "milk" }, snapshot);
        doc.Add(scan[1], new() { Id = "water" }, snapshot);
        Assert.Equal(doc.Id, doc.Count.DocumentId);
        Assert.Equal("db1", doc.Count.CacheEpoch);
        Assert.Equal(14, doc.Count.Lines[0].ExpectedRevision);
        Assert.Equal(1001, doc.Count.Lines[0].CountedQuantityMilli);
        Assert.Equal(4505, doc.Count.Lines[0].SurplusUnitCostKopecks);
        Assert.Equal("2027-01-21", doc.Count.Lines[0].SurplusExpirationDate);
        Assert.Equal(0, doc.Count.Lines[1].CountedQuantityMilli);
        Assert.False(doc.Count.Lines[1].HasSurplusUnitCostKopecks);
        Assert.Throws<FormatException>(() => doc.Add(scan[1], new() { Id = "milk" }, snapshot));
        snapshot.CacheEpoch = "db2";
        Assert.Throws<FormatException>(() => doc.Add(scan[1], new() { Id = "bread" }, snapshot));
    }

    [Fact]
    public void RevaluationLocksPreviousPrice()
    {
        var draft = new Draft(new(Operation.Revalue, "w", "", "retail", "", ""));
        draft.Add(Scan.Read("12345678;12.34", Operation.Revalue).Single(), new() { Id = "a" }, quote: new()
        {
            SupportsDiscountPreservingRevaluation = true,
            Price = new() { Id = "version", AmountKopecks = 1000, IncludesVat = false, DiscountBasisPoints = 1250 },
            VatRate = new() { RateBasisPoints = 2000 }
        });
        Assert.Equal("version", draft.Revalue.Lines.Single().ExpectedPriceId);
        Assert.Equal(1234, draft.Revalue.Lines.Single().AmountKopecks);
        Assert.True(draft.RequiresDiscountPreservation);
        var preview = Assert.Single(draft.Preview);
        Assert.Contains($"скидка {12.5m:0.##}% сохраняется", preview);
        Assert.Contains($"за единицу {10.50m:N2} → {12.96m:N2} ₽", preview);
    }

    [Theory]
    [InlineData("12345678;-0,01;1")]
    [InlineData("12345678;0;1")]
    [InlineData("12345678;1,0001;2")]
    [InlineData("12345678;1;2,001")]
    [InlineData("12345678;1;4;2026-02-29")]
    [InlineData("12345678;1")]
    [InlineData("1234567A;1;1")]
    public void InvalidReceiptsFailBeforePosting(string input) =>
        Assert.Throws<FormatException>(() => Scan.Read(input, Operation.Receipt));

    [Fact]
    public void OrdinaryReceiptCannotBypassSpecializedOperations()
    {
        var doc = new Draft(new(Operation.Receipt, "warehouse", "supplier", "", "", ""));
        var scan = Scan.Read("12345678;3;2", Operation.Receipt).Single();
        Assert.Throws<FormatException>(() => doc.Add(scan, new() { Id = "a", EgaisAlcohol = true }));
        Assert.Throws<FormatException>(() => doc.Add(scan, new() { Id = "b", MarkingGroupId = 8 }));
        doc.Add(scan, new() { Id = "c" });
        Assert.Equal("supplier", doc.Receipt.SupplierId);
        Assert.Equal(3000, doc.Receipt.Lines.Single().QuantityMilli);
    }

    [Fact]
    public void MatchingRequiresExactMappingQuantitiesAndRealUnregulatedDocument()
    {
        var record = new ReceptionRecord { Status = "pending", Lines = { new InvoiceLine { SupplierSku = "sku", QuantityMilli = 1250 } } };
        Dictionary<string, long> scans = new() { ["id"] = 1250 };
        Assert.False(ReceiptReview.Compare(record, scans).CanPost);
        record.ProductIds.Add("sku", "id");
        Assert.True(ReceiptReview.Compare(record, scans).CanPost);
        Assert.False(ReceiptReview.Compare(record, new Dictionary<string, long> { ["id"] = 1249 }).CanPost);
        Assert.False(ReceiptReview.Compare(record, new Dictionary<string, long> { ["other"] = 1250 }).CanPost);
        record.Simulation = true;
        Assert.False(ReceiptReview.Compare(record, scans).CanPost);
        record.Simulation = false;
        record.Lines[0].RegulatorySystems.Add(RegulatorySystem.Egais);
        Assert.False(ReceiptReview.Compare(record, scans).CanPost);
    }

    [Fact]
    public void ReceptionQueueIncludesOnlyLivePendingDocumentsAndReadsSummaryStates()
    {
        ReceptionRecord[] records =
        [
            new() { Id = "ordinary", Status = "pending", Position = 2, EdoStatus = "unsigned_import" },
            new() { Id = "test", Status = "pending", Position = 8, Simulation = true, EgaisStatus = "simulated" },
            new() { Id = "posted", Status = "posted", Position = 6 },
            new() { Id = "reversed", Status = "reversed", Position = 7 },
            new() { Id = "special", Status = "pending", Position = 4, EgaisStatus = "manual_review_required",
                MarkingStatus = "manual_review_required", MercuryStatus = "manual_review_required" },
            new() { Id = "unknown", Status = "future_state", Position = 5 }
        ];
        var queue = ReceptionQueue.Select(records, actionOnly: true);
        Assert.Equal(["special", "ordinary"], queue.Select(row => row.Record.Id));
        Assert.Equal(ReceptionTask.Specialized, queue[0].Action.Category);
        Assert.Equal("ЕГАИС, Честный знак, Меркурий", queue[0].Action.Systems);
        Assert.Equal(ReceptionTask.Ordinary, queue[1].Action.Category);
        Assert.Equal(["special", "ordinary", "test", "reversed", "posted", "unknown"],
            ReceptionQueue.Select(records, actionOnly: false).Select(row => row.Record.Id));
    }

    [Fact]
    public void ReceptionQueueDescribesOnlyAvailableNextSteps()
    {
        var record = new ReceptionRecord { Status = "pending", Lines = { new InvoiceLine { SupplierSku = "sku" } } };
        var task = ReceptionQueue.ActionFor(record);
        Assert.Contains("сопоставьте", task.Detail(record, clerk: true));
        Assert.Contains("просмотр", task.Detail(record, clerk: false));
        record.ProductIds.Add("sku", "product");
        Assert.Contains("сверьте", task.Detail(record, clerk: true));
        record.MarkingStatus = "manual_review_required";
        Assert.Contains("Обычная приёмка недоступна", ReceptionQueue.ActionFor(record).Detail(record, clerk: true));
    }

    [Fact]
    public void PriceTagUsesRegisterRoundingDiscountVatAndSafeText()
    {
        var page = OfficeWindow.LabelPage(new StockItem { Name = "<b>сыр</b>" }, new GetProductPriceReply
        {
            Price = new ProductPrice { AmountKopecks = 10000, DiscountBasisPoints = 500 },
            VatRate = new VatRate { RateBasisPoints = 2000 }
        }, "Тип", "2027-01-01");
        Assert.Contains("114,00", page);
        Assert.Contains("&lt;b&gt;", page);
        Assert.DoesNotContain("<b>", page);
        Assert.Equal("\"'=1+1\"", OfficeWindow.CsvField("=1+1"));
    }

    [Fact]
    public async Task CashierAccessAdministrationRequiresAnAdminSession()
    {
        await using var api = new OfficeClient("http://127.0.0.1:5080");
        Assert.False(api.CanManageRegisterAccess);
        await Assert.ThrowsAsync<FormatException>(() => api.CreateRegisterEmployeeAsync("demo", "synthetic-password", ["cashier"]));
        await Assert.ThrowsAsync<FormatException>(() => api.SetRegisterPinAsync(Guid.NewGuid().ToString(), "Демо", "001"));
        await Assert.ThrowsAsync<FormatException>(() => api.ProvisionRegisterTerminalAsync(Guid.NewGuid()));
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<OfficeApp>().UseHeadless(new());

    [Fact]
    public async Task DesktopStartsOnLoginAndRejectsPlainHttpWithoutNetwork()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OfficeTests).Assembly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.Dispatch(() =>
        {
            var window = new OfficeWindow();
            window.Show();
            try
            {
                Assert.True(window.FindControl<StackPanel>("LoginPanel")!.IsVisible);
                Assert.False(window.FindControl<TabItem>("RegisterAccessPage")!.IsVisible);
                Assert.NotEqual('\0', window.FindControl<TextBox>("RegisterEmployeePin")!.PasswordChar);
                Assert.NotEqual('\0', window.FindControl<TextBox>("RegisterTerminalKey")!.PasswordChar);
                Assert.False(window.FindControl<Grid>("Desk")!.IsVisible);
                window.FindControl<TextBox>("Server")!.Text = "http://example.test";
                var password = window.FindControl<TextBox>("Password")!;
                password.Text = "synthetic";
                window.FindControl<StackPanel>("LoginPanel")!.Children.OfType<Button>().Single()
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("", password.Text);
                Assert.Contains("HTTPS", window.FindControl<TextBlock>("StatusLine")!.Text);
                Assert.False(window.FindControl<Grid>("Desk")!.IsVisible);
            }
            finally { window.Close(); }
        }, timeout.Token);
    }
}
