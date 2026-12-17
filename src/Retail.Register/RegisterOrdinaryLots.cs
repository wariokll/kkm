using System.Globalization;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class RegisterSession
{
    public Task<ListOrdinaryExpiryLotsReply> ListOrdinaryLotsAsync(string warehouse, string product, DateOnly date,
        long afterLotId, CancellationToken token) => _stock.ListOrdinaryExpiryLotsAsync(new()
    {
        WarehouseId = warehouse, ProductId = product, OperationalDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        InteractionMode = LotExpiryInteractionMode.ManualSelection, AfterLotId = afterLotId, PageSize = 20
    }, Headers, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync;

    public Task<ResolveOrdinaryExpiryLotReply> ResolveOrdinaryLotAsync(string warehouse, string product, DateOnly date,
        string code, CancellationToken token) => _stock.ResolveOrdinaryExpiryLotAsync(new()
    {
        WarehouseId = warehouse, ProductId = product, OperationalDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        InteractionMode = LotExpiryInteractionMode.InternalLotCode, LotCode = code
    }, Headers, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync;
}
