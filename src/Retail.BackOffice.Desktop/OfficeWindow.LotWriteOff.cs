using Avalonia.Interactivity;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private (string Warehouse, string Product)? lotsFor;
    // In-memory only; a different server or account cannot reopen this exact request.
    private readonly Dictionary<(Uri Server, string User), LotWriteOffResult> unresolvedLotWriteOffs = [];

    private void ClearLotList()
    {
        lotsFor = null;
        Lots.ItemsSource = null;
        UpdateLotWriteOffAction();
    }

    private bool ReadSelectedLot(out Choice<string> warehouse, out StockItem product, out StockLot lot)
    {
        if (Warehouse.SelectedItem is Choice<string> selectedWarehouse
            && Balances.SelectedItem is Choice<StockItem> selectedProduct
            && Lots.SelectedItem is Choice<StockLot> selectedLot
            && lotsFor == (selectedWarehouse.Value, selectedProduct.Value.ProductId)
            && selectedLot.Value.LotId > 0 && selectedLot.Value.QuantityMilli > 0)
        {
            warehouse = selectedWarehouse;
            product = selectedProduct.Value;
            lot = selectedLot.Value;
            return true;
        }
        warehouse = null!;
        product = null!;
        lot = null!;
        return false;
    }

    private void UpdateLotWriteOffAction()
    {
        var allowed = session is { Rights.Clerk: true };
        var pending = allowed && unresolvedLotWriteOffs.ContainsKey((session!.Endpoint, session.User.Id));
        StartLotWriteOff.IsVisible = allowed;
        StartLotWriteOff.IsEnabled = allowed && (pending || ReadSelectedLot(out _, out _, out _));
        StartLotWriteOff.Content = pending ? "Сверить отложенное списание…" : "Списать выбранную партию…";
        UpdateLotLabelAction();
    }

    private void OpenLotWriteOff(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var client = Api;
        if (!client.Rights.Clerk) throw new FormatException("Списывать партии может только товаровед.");
        var identity = (client.Endpoint, client.User.Id);
        unresolvedLotWriteOffs.TryGetValue(identity, out var pending);
        LotWriteOffTarget target;
        if (pending?.Pending is { } exact)
        {
            target = exact.Target;
        }
        else
        {
            if (!ReadSelectedLot(out var warehouse, out var stockItem, out var lot))
                throw new FormatException("Загрузите и выберите партию текущего товара на выбранном складе.");
            var product = await client.StockApi.GetProductAsync(new() { ProductId = stockItem.ProductId }, client.Call);
            if (product.Id != stockItem.ProductId)
                throw new FormatException("Сервер вернул другой товар. Обновите список остатков.");
            target = LotWriteOffTarget.From(warehouse.Value, warehouse.Label, product, lot);
        }
        var dialog = new LotWriteOffWindow(client, target, pending);
        await dialog.ShowDialog(this);
        if (dialog.Result.Pending is { } unresolved)
        {
            unresolvedLotWriteOffs[identity] = dialog.Result;
            DocumentId.Text = unresolved.Id;
            StatusLine.Text = $"Результат списания {unresolved.Id} не подтверждён. Сверьте UUID или повторите только отложенный запрос.";
        }
        else if (dialog.Result.Confirmed is { } confirmed)
        {
            unresolvedLotWriteOffs.Remove(identity);
            DocumentId.Text = confirmed.DocumentId;
            var status = confirmed.Duplicate ? $"Списание {confirmed.DocumentId} уже было обработано; повторного движения нет."
                : $"Списание {confirmed.DocumentId} проведено по партии №{target.LotId}.";
            try
            {
                await RefreshAfterLotWriteOff(client, target);
                StatusLine.Text = status;
            }
            catch (Exception error) when (error is RpcException or OperationCanceledException)
            {
                StatusLine.Text = status + " Остатки не обновлены; загрузите их заново.";
            }
        }
        else StatusLine.Text = "Списание не выполнено.";
        UpdateLotWriteOffAction();
    });

    private async Task RefreshAfterLotWriteOff(OfficeClient client, LotWriteOffTarget target)
    {
        if (Warehouse.SelectedItem is not Choice<string> warehouse || warehouse.Value != target.WarehouseId
            || Balances.SelectedItem is not Choice<StockItem> selection || selection.Value.ProductId != target.ProductId)
            return;

        var balance = await client.StockApi.GetBalanceAsync(new()
        {
            WarehouseId = target.WarehouseId, ProductId = target.ProductId
        }, client.Call);
        selection.Value.QuantityMilli = balance.QuantityMilli;
        FilterStock();
        Balances.SelectedItem = Balances.Items.OfType<Choice<StockItem>>().FirstOrDefault(row => row.Value.ProductId == target.ProductId);
        if (Balances.SelectedItem is not null)
            ShowLots(target.WarehouseId, selection.Value, balance);
    }
}
