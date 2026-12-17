using Avalonia.Interactivity;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private const string LotPreviewPaymentUnavailable = "Учебный режим партий: оплату не принимайте. Просмотр не резервирует товар.";
    private readonly string? _lotPreviewLab = Environment.GetEnvironmentVariable("RETAIL_REGISTER_LOT_PREVIEW_LAB");
    private RegisterLotPreviewWindow? _lotPreviewWindow;
    private RegisterLotContext? _lotPreviewContext;
    private RegisterLotSelection? _lotPreviewSelection;

    private LotExpiryInteractionMode LotMode => _session is { } session && WarehousePicker.SelectedItem is Warehouse warehouse
        ? RegisterLotPreview.LabMode(session.Origin, _usesPoscenter, warehouse.Id, _lotPreviewLab)
        : LotExpiryInteractionMode.SummaryOnly;

    private static bool IsOrdinaryLotLine(BasketLine line) => !line.Product.Alcohol && !line.Product.RequiresEgaisMark
        && line.MarkingCodes is null && line.EgaisMarks is null;

    // No preview result is an authorization. Until a durable exact prepare exists, block new ordinary payment in the isolated lab.
    // Existing pending fiscal, return and replay paths deliberately do not call this guard.
    private bool LotPreviewBlocksPayment => LotMode != LotExpiryInteractionMode.SummaryOnly
        && _basket?.Lines.Any(IsOrdinaryLotLine) == true;

    private RegisterLotContext? CurrentLotContext()
    {
        if (_basket is not { } basket || WarehousePicker.SelectedItem is not Warehouse warehouse || basket.WarehouseId != warehouse.Id
            || BasketResults.SelectedItem is not BasketRow row || !IsOrdinaryLotLine(row.Line)
            || LotMode == LotExpiryInteractionMode.SummaryOnly) return null;
        try
        {
            var quantity = ParseQuantity(BasketQuantity.Text);
            if (quantity != row.Line.QuantityMilli) return null;
            return new RegisterLotContext(basket.ReceiptId, warehouse.Id, row.Line.Product.Id, quantity,
                DateOnly.FromDateTime(DateTime.Today), LotMode);
        }
        catch (BasketException) { return null; }
    }

    private void RefreshLotPreview()
    {
        var current = CurrentLotContext();
        if (_lotPreviewContext is not null && _lotPreviewContext != current) _lotPreviewWindow?.Close();
        if (_lotPreviewSelection?.Context != current) _lotPreviewSelection = null;
        LotPreviewAction.IsVisible = LotMode != LotExpiryInteractionMode.SummaryOnly
            && BasketResults.SelectedItem is BasketRow row && IsOrdinaryLotLine(row.Line);
        LotPreviewAction.IsEnabled = current is not null && CanEditBasket && _session is { IsOffline: false };
        LotPreviewAction.Content = _lotPreviewSelection is { } selected ? $"Партия №{selected.LotId} · просмотр"
            : LotMode == LotExpiryInteractionMode.InternalLotCode ? "Сканировать код партии…" : "Выбрать партию…";
    }

    private async void OnOpenLotPreview(object? sender, RoutedEventArgs args)
    {
        if (_busy || !CanEditBasket || _lotPreviewWindow is not null || _session is not { IsOffline: false } session
            || WarehousePicker.SelectedItem is not Warehouse warehouse || BasketResults.SelectedItem is not BasketRow row
            || CurrentLotContext() is not { } context) return;
        _lotPreviewSelection = null;
        RefreshLotPreview();
        var dialog = new RegisterLotPreviewWindow(context, row.Line.Product.Name, warehouse.Name, row.Line.Product.Unit,
            (after, token) => session.ListOrdinaryLotsAsync(context.WarehouseId, context.ProductId, context.Date, after, token),
            (code, token) => session.ResolveOrdinaryLotAsync(context.WarehouseId, context.ProductId, context.Date, code, token));
        _lotPreviewContext = context;
        _lotPreviewWindow = dialog;
        try
        {
            RegisterNumberEntry.FitHeight(dialog, this);
            var selection = await dialog.ShowDialog<RegisterLotSelection?>(this);
            if (ReferenceEquals(_session, session) && selection?.Context == CurrentLotContext() && CanEditBasket)
                _lotPreviewSelection = selection;
        }
        finally
        {
            _lotPreviewWindow = null;
            _lotPreviewContext = null;
            RefreshLotPreview();
            if (IsVisible) FocusInput();
        }
    }
}
