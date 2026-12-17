using System.Text;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Grpc.Core;

namespace Retail.BackOffice.Desktop;

internal sealed record LotLabelDestination(string Name,Func<Task<Stream>> OpenWrite);

public partial class OfficeWindow
{
    private readonly Func<string,Task<LotLabelDestination?>> pickLotLabel;

    private void UpdateLotLabelAction()
    {
        var allowed = session is { Rights.Clerk: true };
        SaveLotExpiryLabel.IsVisible = allowed;
        SaveLotExpiryLabel.IsEnabled = allowed && ExpiryDate.SelectedDate.HasValue
            && ReadSelectedLot(out _,out _,out var lot) && LotHasNoKnownTrace(lot);
    }

    private static bool LotHasNoKnownTrace(Retail.Inventory.V1.StockLot lot) =>
        lot.EgaisForm2Id.Length == 0 && lot.EgaisRegistrationId.Length == 0 && lot.EgaisAlcoholCode.Length == 0
        && lot.EgaisWaybillLine.Length == 0 && lot.ProductionBatchNumber.Length == 0;

    private void ExportLotExpiryLabel(object? sender,RoutedEventArgs e) => Run(async () =>
    {
        var client = Api;
        if (!client.Rights.Clerk) throw new FormatException("Этикетку партии может сохранить товаровед или администратор.");
        if (!ReadSelectedLot(out var warehouse,out var sku,out var lot) || !LotHasNoKnownTrace(lot)
            || ExpiryDate.SelectedDate is not { } selectedDate)
        {
            throw new FormatException("Выберите обычную учётную партию текущего товара и дату.");
        }
        var expectedWarehouse = warehouse.Value;
        var expectedProduct = sku.ProductId;
        var expectedLot = lot.LotId;
        var date = DateOnly.FromDateTime(selectedDate.Date);

        bool StillSelected() => ReferenceEquals(session,client) && ExpiryDate.SelectedDate is { } currentDate
            && DateOnly.FromDateTime(currentDate.Date) == date
            && ReadSelectedLot(out var currentWarehouse,out var currentSku,out var currentLot)
            && currentWarehouse.Value == expectedWarehouse && currentSku.ProductId == expectedProduct
            && currentLot.LotId == expectedLot && LotHasNoKnownTrace(currentLot);

        var firstCheck = await Verify();
        if (!StillSelected()) throw new FormatException("Выбор партии или дата изменились. Повторите проверку.");
        var destination = await pickLotLabel($"Учебная-LOT1-{expectedLot}.svg");
        if (destination is null) { StatusLine.Text = "Сохранение учебной этикетки отменено."; return; }
        if (!StillSelected()) throw new FormatException("Выбор партии или дата изменились. Этикетка не сохранена.");
        // The native save dialog can stay open while stock or authorization changes.
        var finalCheck = await Verify();
        if (!StillSelected() || finalCheck.Code != firstCheck.Code || finalCheck.Expiration != firstCheck.Expiration)
            throw new FormatException("Данные партии изменились. Этикетка не сохранена.");
        var svg = finalCheck.Svg();
        active!.Token.ThrowIfCancellationRequested();
        await using var stream = await destination.OpenWrite();
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream,new UTF8Encoding(false));
        await writer.WriteAsync(svg.AsMemory(),active.Token);
        StatusLine.Text = $"Учебная этикетка партии №{expectedLot} сохранена: {destination.Name}. Это не разрешение на продажу.";

        async Task<OrdinaryLotLabel> Verify()
        {
            try
            {
                return await client.ReadOrdinaryLotLabelAsync(expectedWarehouse,warehouse.Label,expectedProduct,sku.Name,expectedLot,date);
            }
            catch (InvalidDataException error)
            {
                throw new FormatException(error.Message,error);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unimplemented or StatusCode.NotFound
                or StatusCode.FailedPrecondition or StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                throw new FormatException(error.StatusCode switch
                {
                    StatusCode.Unimplemented => "Сервер не поддерживает учебные этикетки LOT1. Код не создан.",
                    StatusCode.NotFound => "Нет подтверждения выбранной свободной партии или кода. Обновите список.",
                    StatusCode.FailedPrecondition => "Этикетка LOT1 доступна только для обычных, нерегулируемых партий.",
                    _ => "Не удалось связаться с сервером. Этикетка не создана."
                },error);
            }

        }
    });

    private async Task<LotLabelDestination?> PickLotLabelAsync(string name)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Сохранить учебную этикетку партии LOT1",
            SuggestedFileName = name,
            DefaultExtension = "svg",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("Этикетка SVG") { Patterns = ["*.svg"], MimeTypes = ["image/svg+xml"] }]
        });
        if (file is null) return null;
        if (file.TryGetLocalPath() is not { } localPath || !Path.IsPathFullyQualified(localPath)
            || new Uri(localPath).IsUnc || !Path.GetExtension(localPath).Equals(".svg",StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Выберите локальный файл с расширением SVG.");
        }
        return new(file.Name,() => Task.FromResult<Stream>(new FileStream(localPath,FileMode.Create,FileAccess.Write,FileShare.None,
            bufferSize:4096,FileOptions.Asynchronous)));
    }
}
