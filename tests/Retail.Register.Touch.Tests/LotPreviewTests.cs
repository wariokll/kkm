using Avalonia.Controls;
using Avalonia.Headless;
using Grpc.Core;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    private const string LotEpoch = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PreviewDate = "2032-05-02";
    private static readonly DateOnly LotDate = new(2032, 5, 2);
    private static RegisterLotContext LotContext(LotExpiryInteractionMode mode) =>
        new(Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), 1250, LotDate, mode);
    private static OrdinaryExpiryLot LotRow(long lot, long free, StockLotExpiryStatus status, string date) =>
        new() { LotId = lot, ExpirationDate = date, FreeQuantityMilli = free, Status = status, LotCode = $"LOT1:{LotEpoch}:{lot}" };

    [Fact]
    public void LotCodesAndModeHaveNoNumericOrRemoteFallback()
    {
        Assert.True(RegisterLotPreview.TryCode($"LOT1:{LotEpoch}:42", out var id));
        Assert.Equal(42, id);
        foreach (var bad in new[] { "2000000000015", "42", $"LOT1:{LotEpoch}:042", $"LOT1:{LotEpoch.ToUpperInvariant()}:42", $"LOT1:{LotEpoch}:0" })
            Assert.False(RegisterLotPreview.TryCode(bad, out _));
        var warehouse = Guid.NewGuid().ToString();
        Assert.Equal(LotExpiryInteractionMode.SummaryOnly, RegisterLotPreview.LabMode("http://localhost:5080", false, warehouse, null));
        Assert.Equal(LotExpiryInteractionMode.InternalLotCode, RegisterLotPreview.LabMode("http://localhost:5080", false, warehouse, $"{warehouse}=scan"));
        Assert.Equal(LotExpiryInteractionMode.ManualSelection, RegisterLotPreview.LabMode("http://localhost:5080", false, warehouse, $"{warehouse}=manual"));
        Assert.Equal(LotExpiryInteractionMode.SummaryOnly, RegisterLotPreview.LabMode("https://example.test", false, warehouse, $"{warehouse}=scan"));
        Assert.Equal(LotExpiryInteractionMode.SummaryOnly, RegisterLotPreview.LabMode("http://localhost:5080", true, warehouse, $"{warehouse}=scan"));
        Assert.Equal(LotExpiryInteractionMode.SummaryOnly, RegisterLotPreview.LabMode("http://localhost:5080", false, Guid.NewGuid().ToString(), $"{warehouse}=scan"));
        Assert.Equal(LotExpiryInteractionMode.SummaryOnly, RegisterLotPreview.LabMode("http://localhost:5080", false, warehouse, $"{warehouse}=scan,{warehouse}=manual"));
    }

    [Fact]
    public Task ManualLotPreviewShowsAllGroupsAndUsesExplicitChoiceAt800By600() => InLotWindow(async owner =>
    {
        var context = LotContext(LotExpiryInteractionMode.ManualSelection);
        List<long> cursors = [];
        var dialog = new RegisterLotPreviewWindow(context, "Весовой товар", "Склад", "кг", (after, _) =>
        {
            cursors.Add(after);
            return Task.FromResult(after == 0 ? new ListOrdinaryExpiryLotsReply
            {
                OperationalDate = PreviewDate, HasMore = true, NextAfterLotId = 42,
                Lots = { LotRow(41, 500, StockLotExpiryStatus.Expired, "2032-05-01"), LotRow(42, 2250, StockLotExpiryStatus.DatedNotExpired, PreviewDate) }
            } : new() { OperationalDate = PreviewDate, Lots = { LotRow(43, 3000, StockLotExpiryStatus.Undated, "") } });
        }, (_, _) => throw new InvalidOperationException("Manual mode cannot resolve a code."));
        var choice = dialog.ShowDialog<RegisterLotSelection?>(owner);
        Tap(dialog, "LotQuery");
        var rows = Find<ListBox>(dialog, "LotCandidates");
        Assert.Contains("просрочено", rows.Items[0]?.ToString());
        Assert.Contains("2032-05-02", rows.Items[1]?.ToString());
        Assert.Contains("2,25", rows.Items[1]?.ToString());
        Assert.False(Find<TextBox>(dialog, "LotCode").IsEffectivelyVisible);
        rows.SelectedIndex = 0;
        Assert.False(Find<Button>(dialog, "LotApply").IsEnabled);
        rows.SelectedIndex = 1;
        Assert.True(Find<Button>(dialog, "LotApply").IsEnabled);
        Tap(dialog, "LotQuery");
        Assert.Equal(new long[] { 0, 42 }, cursors);
        Assert.False(choice.IsCompleted);
        Assert.False(Find<Button>(dialog, "LotApply").IsEnabled);
        Assert.Contains("без даты", Assert.Single(rows.Items)?.ToString());
        rows.SelectedIndex = 0;
        Tap(dialog, "LotApply");
        var picked = Assert.IsType<RegisterLotSelection>(await choice);
        Assert.Equal(context, picked.Context);
        Assert.Equal(43, picked.LotId);
    });

    [Fact]
    public Task ScanLotPreviewRejectsEANAndDiscardsOldReplyAfterScanChanges() => InLotWindow(async owner =>
    {
        var older = new TaskCompletionSource<ResolveOrdinaryExpiryLotReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        var first = LotRow(41, 3000, StockLotExpiryStatus.Undated, "");
        var second = LotRow(42, 3000, StockLotExpiryStatus.DatedNotExpired, PreviewDate);
        var called = 0;
        var dialog = new RegisterLotPreviewWindow(LotContext(LotExpiryInteractionMode.InternalLotCode), "Товар", "Склад", "кг",
            (_, _) => throw new InvalidOperationException("Scan must never fall back to manual."), (code, token) =>
            {
                called++;
                if (code == first.LotCode) { oldToken = token; return older.Task; }
                if (code != second.LotCode)
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "protected group"));
                return Task.FromResult(new ResolveOrdinaryExpiryLotReply { OperationalDate = PreviewDate, Lot = second });
            });
        var result = dialog.ShowDialog<RegisterLotSelection?>(owner);
        var scanner = Find<TextBox>(dialog, "LotCode");
        Assert.Null(RegisterNumberEntry.For(scanner.Name));
        scanner.Text = "2000000000015";
        Tap(dialog, "LotQuery");
        Assert.Equal(0, called);
        Assert.Contains("не EAN", Find<TextBlock>(dialog, "LotStatus").Text);
        scanner.Text = $"LOT1:{LotEpoch}:15";
        Tap(dialog, "LotQuery");
        Assert.Contains("обычный подбор партий недоступен", Find<TextBlock>(dialog, "LotStatus").Text);
        Assert.False(Find<Button>(dialog, "LotApply").IsEnabled);
        scanner.Text = first.LotCode;
        Tap(dialog, "LotQuery");
        scanner.Text = second.LotCode;
        Update(dialog);
        Assert.True(oldToken.IsCancellationRequested);
        Tap(dialog, "LotQuery");
        older.SetResult(new() { OperationalDate = PreviewDate, Lot = first });
        await Task.Yield();
        Update(dialog);
        Assert.Contains("№42", Find<TextBlock>(dialog, "LotDetail").Text);
        Assert.False(Find<ListBox>(dialog, "LotCandidates").IsEffectivelyVisible);
        Assert.False(result.IsCompleted);
        Tap(dialog, "LotApply");
        Assert.Equal(42, (await result)!.LotId);
    });

    private static async Task InLotWindow(Func<Window, Task> test)
    {
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await headless.Dispatch(async () =>
        {
            var owner = new Window { Width = 800, Height = 600 };
            owner.Show();
            try { await test(owner); }
            finally { owner.Close(); }
            return true;
        }, limit.Token);
    }
}
