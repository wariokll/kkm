#if EXACT_LOT_FIXTURE
using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless;
using Retail.ExactLot.Fixture.V1;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    [Fact]
    public Task ExactLotTrainingRetriesLostCommitWithDurableSameUuidAndBothInputs() => RunExactLotTraining(markdown: false);

    [Fact]
    public Task ExactLotTrainingMarkdownKeepsSelectedPriceOnRecovery() => RunExactLotTraining(markdown: true);

    private static async Task RunExactLotTraining(bool markdown)
    {
        Assert.Equal("disposable-loopback", Environment.GetEnvironmentVariable("KKM_EXACT_LOT_UI_LIVE"));
        var options = ExactLotFixtureOptions.Read();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = limit.Token;
        using var proof = new ExactLotFixtureChannel(options);
        var cap = await proof.Api.CapabilityAsync(new(), proof.Call(token));
        options.RequireBound(cap);
        var before = await proof.Api.ListPreviewLotsAsync(new()
        {
            WarehouseId = cap.WarehouseId, RegisterId = cap.RegisterId, ProductId = cap.ProductId
        }, proof.Call(token));
        Assert.Equal(2, before.Lots.Count);
        var chosen = before.Lots.Single(lot => lot.LotId == 2);
        var neighbor = before.Lots.Single(lot => lot.LotId == 1);
        if (markdown)
        {
            Assert.True(neighbor.HasStandardUnitAmountKopecks);
            Assert.Equal(1200, neighbor.StandardUnitAmountKopecks);
            Assert.False(neighbor.HasMarkdownUnitAmountKopecks);
            Assert.True(chosen.HasStandardUnitAmountKopecks);
            Assert.Equal(1200, chosen.StandardUnitAmountKopecks);
            Assert.True(chosen.HasMarkdownUnitAmountKopecks);
            Assert.Equal(850, chosen.MarkdownUnitAmountKopecks);
            Assert.True(Guid.TryParseExact(chosen.MarkdownId, "D", out _));
        }
        var traffic = new ConcurrentQueue<(string Path, byte[] Body)>();
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        await headless.Dispatch(async () =>
        {
            var mismatchPath = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(options.StatePath)!, "wrong"));
            var mismatch = new ExactLotFixtureWindow(options with
            { Cashier = Guid.NewGuid().ToString(), StatePath = Path.Combine(mismatchPath.FullName, "exact-lot-fixture.sqlite") },
                new FixtureTraffic(traffic, dropCommit: false));
            mismatch.Show();
            try
            {
                Tap(mismatch, "ExactFixtureConnect");
                await Until(() => Find<TextBlock>(mismatch, "ExactFixtureStatus").Text?.Contains("не подтвердил привязку", StringComparison.Ordinal) == true);
                Assert.False(Find<Button>(mismatch, "ExactFixtureManual").IsEnabled);
                Assert.False(Find<Button>(mismatch, "ExactFixtureAdvance").IsEnabled);
                Assert.EndsWith("/Capability", Assert.Single(traffic).Path);
            }
            finally { mismatch.Close(); }
            traffic.Clear();

            var first = new ExactLotFixtureWindow(options, new FixtureTraffic(traffic, dropCommit: true, dropBegin: true));
            first.Show();
            string receiptId;
            try
            {
                Tap(first, "ExactFixtureConnect");
                await Until(() => Find<Button>(first, "ExactFixtureManual").IsEnabled);
                Assert.Equal(800, first.ClientSize.Width);
                Assert.Equal(600, first.ClientSize.Height);
                Tap(first, "ExactFixtureManual");
                await Until(() => first.OwnedWindows.Any(child => child.IsVisible));
                var dialog = OnlyDialog(first);
                Tap(dialog, "LotQuery");
                await Until(() => Find<ListBox>(dialog, "LotCandidates").ItemCount == 2);
                var list = Find<ListBox>(dialog, "LotCandidates");
                if (markdown)
                {
                    list.SelectedIndex = 0;
                    var regular = Find<TextBlock>(dialog, "LotDetail").Text;
                    Assert.Contains("Обычная цена 12,00 ₽", regular);
                    Assert.DoesNotContain("Уценка", regular);
                }
                list.SelectedIndex = 1;
                if (markdown) AssertMarkdownLabel(Find<TextBlock>(dialog, "LotDetail").Text);
                Tap(dialog, "LotApply");
                await Until(() => Details(first).Contains("№2", StringComparison.Ordinal));
                Tap(first, "ExactFixtureScan");
                await Until(() => first.OwnedWindows.Any(child => child.IsVisible));
                dialog = OnlyDialog(first);
                var scanner = Find<TextBox>(dialog, "LotCode");
                Tap(dialog, scanner);
                dialog.KeyTextInput(chosen.Code);
                Assert.Equal(chosen.Code, scanner.Text);
                Tap(dialog, "LotQuery");
                await Until(() => Find<Button>(dialog, "LotApply").IsEnabled);
                Assert.Contains("№2", Find<TextBlock>(dialog, "LotDetail").Text);
                if (markdown) AssertMarkdownLabel(Find<TextBlock>(dialog, "LotDetail").Text);
                Tap(dialog, "LotApply");
                await Until(() => Details(first).Contains("№2", StringComparison.Ordinal));
                if (markdown) AssertMarkdownLabel(Details(first));
                Assert.DoesNotContain(traffic, call => call.Path.EndsWith("/Prepare", StringComparison.Ordinal));
                Tap(first, "ExactFixtureAdvance");
                await Until(() => new ExactLotFixtureJournal(options).Read()?.Phase == ExactLotPhase.Prepared);
                var prepared = new ExactLotFixtureJournal(options).Read()!;
                receiptId = prepared.Request.ReceiptId;
                var line = Assert.Single(prepared.Quote!.Lines);
                Assert.Equal(2, line.Selection.LotId);
                Assert.Equal(1000, line.Selection.QuantityMilli);
                if (markdown)
                {
                    Assert.Equal(850, line.TotalKopecks);
                    Assert.Equal(850, line.UnitAmountKopecks);
                    Assert.Equal(1200, line.StandardUnitAmountKopecks);
                    Assert.Equal(chosen.MarkdownId, line.MarkdownId);
                    AssertMarkdownLabel(Details(first));
                    Assert.Contains("При начале стенд снова сверит цену", Details(first));
                }
                else
                {
                    Assert.Equal(1200, line.TotalKopecks);
                    Assert.Equal(200, line.VatKopecks);
                }
                Assert.Equal(32, prepared.Quote.Claim.Length);
                Assert.Equal(receiptId, Find<TextBox>(first, "ExactFixtureReceipt").Text);
                Tap(first, "ExactFixtureAdvance");
                await Until(() => Find<TextBlock>(first, "ExactFixtureStatus").Text?.Contains("Нет подтверждения", StringComparison.Ordinal) == true);
                var uncertainBegin = new ExactLotFixtureJournal(options).Read()!;
                Assert.Equal(ExactLotPhase.BeginPending, uncertainBegin.Phase);
                Assert.Equal(prepared.Quote, uncertainBegin.Quote);
                Tap(first, "ExactFixtureAdvance");
                await Until(() => new ExactLotFixtureJournal(options).Read()?.Phase == ExactLotPhase.Begun);
                Tap(first, "ExactFixtureAdvance");
                await Until(() => Find<TextBlock>(first, "ExactFixtureStatus").Text?.Contains("Нет подтверждения", StringComparison.Ordinal) == true);
                var pending = new ExactLotFixtureJournal(options).Read()!;
                Assert.Equal(ExactLotPhase.CommitPending, pending.Phase);
                Assert.Equal(receiptId, pending.Request.ReceiptId);
                Assert.Equal(prepared.Quote.Claim, pending.Quote!.Claim);
            }
            finally { first.Close(); }

            // New window, channel and SQLite connection, no in-memory claim or selection reused.
            var resumed = new ExactLotFixtureWindow(options, new FixtureTraffic(traffic, dropCommit: false));
            resumed.Show();
            try
            {
                Assert.Equal(receiptId, Find<TextBox>(resumed, "ExactFixtureReceipt").Text);
                Tap(resumed, "ExactFixtureConnect");
                await Until(() => Find<Button>(resumed, "ExactFixtureAdvance").IsEnabled);
                Assert.False(Find<Button>(resumed, "ExactFixtureScan").IsEnabled);
                Assert.False(Find<Button>(resumed, "ExactFixtureManual").IsEnabled);
                if (markdown)
                {
                    AssertMarkdownLabel(Details(resumed));
                    Assert.Contains("после начала не пересчитывается", Details(resumed));
                    Assert.Equal(850, new ExactLotFixtureJournal(options).Read()!.Quote!.TotalKopecks);
                }
                Tap(resumed, "ExactFixtureAdvance");
                await Until(() => new ExactLotFixtureJournal(options).Read()?.Phase == ExactLotPhase.Done);
                Assert.Contains("Оплаты, фискального чека", Find<TextBlock>(resumed, "ExactFixtureStatus").Text);
                Assert.Equal(receiptId, new ExactLotFixtureJournal(options).Read()!.Request.ReceiptId);
            }
            finally { resumed.Close(); }
            Assert.Single(traffic, call => call.Path.EndsWith("/Prepare", StringComparison.Ordinal));
            var starts = traffic.Where(call => call.Path.EndsWith("/Begin", StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, starts.Length);
            Assert.Equal(starts[0].Body, starts[1].Body);
            var commits = traffic.Where(call => call.Path.EndsWith("/CommitEmulated", StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, commits.Length);
            Assert.Equal(commits[0].Body, commits[1].Body);
            Assert.DoesNotContain(traffic, call => call.Path.Contains("retail.inventory.v1.Stock", StringComparison.Ordinal));
            Assert.DoesNotContain(traffic, call => call.Path.EndsWith("/ApplyLotMarkdown", StringComparison.Ordinal)
                || call.Path.EndsWith("/CancelLotMarkdown", StringComparison.Ordinal));
            return true;
        }, token);
        var after = await proof.Api.ListPreviewLotsAsync(new()
        { WarehouseId = cap.WarehouseId, RegisterId = cap.RegisterId, ProductId = cap.ProductId }, proof.Call(token));
        Assert.Equal(before.Lots[0], after.Lots[0]);
        Assert.Equal(chosen.FreeQuantityMilli - 1000, after.Lots.Single(lot => lot.LotId == chosen.LotId).FreeQuantityMilli);

        static void AssertMarkdownLabel(string? text)
        {
            Assert.Contains("Уценка 8,50 ₽", text);
            Assert.Contains("обычная 12,00 ₽", text);
        }
        static string Details(Window window) => Find<TextBlock>(window, "ExactFixtureDetails").Text ?? "";
        static Window OnlyDialog(Window window) => Assert.Single(window.OwnedWindows, child => child.IsVisible);
        async Task Until(Func<bool> done)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (!done()) await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class FixtureTraffic(ConcurrentQueue<(string Path, byte[] Body)> traffic, bool dropCommit, bool dropBegin = false)
        : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        private bool dropCommitReply = dropCommit;
        private bool dropBeginReply = dropBegin;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var sent = await request.Content!.ReadAsByteArrayAsync(token);
            traffic.Enqueue((path, sent));
            var response = await base.SendAsync(request, token);
            if (dropCommitReply && path.EndsWith("/CommitEmulated", StringComparison.Ordinal)) dropCommitReply = false;
            else if (dropBeginReply && path.EndsWith("/Begin", StringComparison.Ordinal)) dropBeginReply = false;
            else return response;
            using (response)
            {
                Assert.NotEmpty(await response.Content.ReadAsByteArrayAsync(token));
                Assert.Equal("0", response.TrailingHeaders.GetValues("grpc-status").Single());
            }
            throw new HttpRequestException("Synthetic lost acknowledgement after a persisted fixture-only transition.");
        }
    }
}
#endif
