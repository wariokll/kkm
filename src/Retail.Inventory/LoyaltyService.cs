using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

[Authorize(Roles = "admin,stock_clerk,cashier")]
internal sealed class LoyaltyService(PostgresInventory inventory) : Loyalty.LoyaltyBase
{
    [Authorize(Roles = "admin")]
    public override Task<AddReferenceReply> SetBonusProgram(BonusProgram request, ServerCallContext context)
    {
        if (request.AccrualBasisPoints is < 0 or > 10000)
        {
            throw Invalid("The bonus accrual rate must be between 0 and 10000 basis points.");
        }

        return inventory.SetBonusProgramAsync(Actor(context), RequiredId(request.Id, "id"), request.AccrualBasisPoints,
            context.CancellationToken);
    }

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<AddReferenceReply> EnrollBonusCard(EnrollBonusCardRequest request, ServerCallContext context) =>
        inventory.EnrollBonusCardAsync(Actor(context), RequiredId(request.Id, "id"),
            RequiredId(request.CustomerId, "customer_id"), CardCode(request.Code), context.CancellationToken);

    public override Task<BonusCard> GetBonusCard(GetBonusCardRequest request, ServerCallContext context) =>
        inventory.GetBonusCardAsync(CardCode(request.Code), context.CancellationToken);

    [Authorize(Roles = "admin,cashier")]
    public override Task<BonusPaymentReservation> ReserveBonusPayment(SubmitRegisterSaleRequest request, ServerCallContext context)
    {
        var lines = StockService.RegisterSaleLines(request);
        var id = RequiredId(request.ReceiptId, "receipt_id");
        var register = RequirePinRegister(RequiredId(request.RegisterId, "register_id"), context);
        RequiredId(request.WarehouseId, "warehouse_id");
        return inventory.ReserveBonusPaymentAsync(Actor(context), id, register, request, lines, context.CancellationToken);
    }

    [Authorize(Roles = "admin,cashier")]
    public override Task<BonusPaymentReservation> ReleaseBonusPayment(ReleaseBonusPaymentRequest request, ServerCallContext context) =>
        inventory.ReleaseBonusPaymentAsync(Actor(context), RequiredId(request.ReservationId, "reservation_id"),
            RequiredId(request.ReceiptId, "receipt_id"), RequirePinRegister(RequiredId(request.RegisterId, "register_id"), context),
            StockService.RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required."),
            context.CancellationToken);

    private static string CardCode(string value)
    {
        var code = value.Trim();
        if (code.Length is < 3 or > 64 || !code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw Invalid("Provide a card code of 3 to 64 letters, digits, hyphens or underscores.");
        }

        return code.ToUpperInvariant();
    }
}
