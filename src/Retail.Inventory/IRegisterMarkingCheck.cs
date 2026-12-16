using Retail.Inventory.V1;

namespace Retail.Inventory;

public sealed record RegisterMarkingItem(RegisterMarkingCode Scan, int ProductGroup);

public interface IRegisterMarkingCheck
{
    Task<PrepareMarkedSaleReply> CheckForCheckoutAsync(IReadOnlyList<RegisterMarkingItem> items, CancellationToken token);
}
