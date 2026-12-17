using Avalonia.Interactivity;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private (string Warehouse, string Product)? lotsFor;
    private readonly Dictionary<(Uri Server,string User),LotWriteOffResult> unresolvedLotWriteOffs = [];
    private readonly string? recoveryDirectory;
    private bool recoveryAwaiting;

    private void DetectLotWriteOffRecovery()
    {
        recoveryAwaiting = false;
        if (recoveryDirectory is null || !OperatingSystem.IsLinux() || session is not { Rights.Clerk: true }) return;
        try
        {
            using var storage = LotWriteOffRecoveryStore.Open(recoveryDirectory);
            recoveryAwaiting = storage.Read() is not null;
        }
        catch (Exception error) when (LocalRecoveryError(error)) { recoveryAwaiting = true; }
    }

    private static bool LocalRecoveryError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or EntryPointNotFoundException;

    private LotWriteOffRecoveryStore? GuardNewFifoWriteOff()
    {
        if (recoveryDirectory is null) return null;
        LotWriteOffRecoveryStore? storage = null;
        try
        {
            storage = LotWriteOffRecoveryStore.Open(recoveryDirectory);
            if (storage.Read() is not null)
                throw new InvalidDataException("A previous write-off is quarantined.");
            return storage;
        }
        catch (Exception error) when (LocalRecoveryError(error))
        {
            storage?.Dispose();
            throw new FormatException("Сначала завершите сверку отложенного списания. Новое списание заблокировано.");
        }
    }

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
        var configured = recoveryDirectory is not null;
        StartLotWriteOff.IsVisible = allowed;
        if (!configured)
        {
            var pending = allowed && unresolvedLotWriteOffs.ContainsKey((session!.Endpoint,session.User.Id));
            StartLotWriteOff.IsEnabled = allowed && (pending || ReadSelectedLot(out _,out _,out _));
            StartLotWriteOff.Content = pending ? "Сверить отложенное списание…" : "Списать выбранную партию…";
        }
        else
        {
            StartLotWriteOff.IsEnabled = allowed && OperatingSystem.IsLinux()
                && (recoveryAwaiting || ReadSelectedLot(out _,out _,out _));
            StartLotWriteOff.Content = !OperatingSystem.IsLinux() ? "Учебное восстановление доступно только на Linux"
                : recoveryAwaiting ? "Сверить отложенное списание…" : "Списать выбранную партию…";
        }
        UpdateLotLabelAction();
    }

    private void OpenLotWriteOff(object? sender,RoutedEventArgs args)
    {
        if (recoveryDirectory is null) OpenLegacyLotWriteOff(sender,args);
        else OpenRecoverableLotWriteOff();
    }

    private void OpenRecoverableLotWriteOff() => Run(async () =>
    {
        var client = Api;
        if (!client.Rights.Clerk) throw new FormatException("Списывать партии может только товаровед.");
        try
        {
            using var storage = LotWriteOffRecoveryStore.Open(recoveryDirectory);
            var pending = storage.Read();
            LotWriteOffTarget target;
            LotWriteOffBinding? binding = null;
            if (pending is not null)
            {
                // No UUID, names, quantity or reason are rendered on a different unverified session.
                await client.VerifyRecoveryScope(pending,client.Call);
                var (_,request) = pending.Decode();
                var line = request.Lines[0];
                var warehouse = (Warehouse.ItemsSource as IEnumerable<Choice<string>>)?.FirstOrDefault(w => w.Value == request.WarehouseId)?.Label
                    ?? request.WarehouseId;
                target = new(request.WarehouseId,warehouse,line.ProductId,line.ProductId,"",line.LotId,0,"","",3,false);
            }
            else
            {
                if (!ReadSelectedLot(out var warehouse, out var stockItem, out var lot))
                    throw new FormatException("Загрузите и выберите партию текущего товара на выбранном складе.");
                var product = await client.StockApi.GetProductAsync(new() { ProductId = stockItem.ProductId }, client.Call);
                if (product.Id != stockItem.ProductId)
                    throw new FormatException("Сервер вернул другой товар. Обновите список остатков.");
                target = LotWriteOffTarget.From(warehouse.Value,warehouse.Label,product,lot);
                if (!target.Regulated)
                {
                    binding = await client.BindLotWriteOff(warehouse.Value,product.Id,lot,client.Call);
                    target = LotWriteOffTarget.From(warehouse.Value,warehouse.Label,product,binding.Lot);
                }
            }
            var dialog = new RecoverableLotWriteOffWindow(client,target,storage,pending,binding);
            await dialog.ShowDialog(this);
            if (dialog.Result.Pending is { } unresolved)
            {
                DocumentId.Text = unresolved.Id;
                StatusLine.Text = $"Результат списания {unresolved.Id} не подтверждён. Сначала сверьте UUID; не создавайте новый документ.";
            }
            else if (dialog.Result.Confirmed is { } confirmed)
            {
                DocumentId.Text = confirmed.DocumentId;
                var status = dialog.Result.Reversed ? $"Списание {confirmed.DocumentId} сверено: документ сторнирован."
                    : confirmed.Duplicate ? $"Списание {confirmed.DocumentId} сверено; повторного движения нет."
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
        }
        catch (Exception error) when (LocalRecoveryError(error) || error is RpcException { StatusCode: StatusCode.Unimplemented or StatusCode.Aborted })
        {
            throw new FormatException("Не удалось безопасно открыть сверку. Проверьте прежний сервер, сотрудника и защищённое хранилище; новое точное списание заблокировано.");
        }
        finally
        {
            DetectLotWriteOffRecovery();
            UpdateLotWriteOffAction();
        }
    });

    private void OpenLegacyLotWriteOff(object? sender, RoutedEventArgs args) => Run(async () =>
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
