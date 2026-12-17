using System.Globalization;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

internal sealed partial class OfficeClient
{
    internal async Task<OrdinaryLotLabel> ReadOrdinaryLotLabelAsync(string warehouseId, string warehouse,
        string productId, string product, long lotId, DateOnly operationalDate)
    {
        if (!Rights.Clerk) throw new FormatException("Этикетку партии может сохранить товаровед или администратор.");
        var date = operationalDate.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var offer = await StockApi.GetOrdinaryExpiryLotForLabelAsync(new()
        {
            WarehouseId = warehouseId, ProductId = productId, LotId = lotId, OperationalDate = date
        },Call);
        if (offer.WarehouseId != warehouseId || offer.ProductId != productId || offer.OperationalDate != date
            || offer.Lot is not { FreeQuantityMilli: > 0 } row || row.LotId != lotId
            || !OrdinaryLotLabel.IsCodeFor(row.LotCode,lotId))
        {
            throw new InvalidDataException("Сервер не подтвердил точный код выбранной партии. Обновите список.");
        }

        // Recheck the returned opaque stamp at the authoritative resolver; the client never creates
        // or derives a code. A mismatched or stale snapshot cannot be saved as a new label.
        var verified = await StockApi.ResolveOrdinaryExpiryLotAsync(new()
        {
            WarehouseId = warehouseId, ProductId = productId, OperationalDate = date,
            InteractionMode = LotExpiryInteractionMode.InternalLotCode, LotCode = row.LotCode
        },Call);
        return OrdinaryLotLabel.Create(warehouseId,warehouse,productId,product,lotId,date,offer,verified);
    }
}
