using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    [Authorize(Roles = "admin,cashier")]
    public override async Task<EgaisReturnCheque> SubmitEgaisReturnCheque(SubmitRegisterReturnRequest request, ServerCallContext context)
    {
        var actor = Actor(context);
        var id = RequiredId(request.ReceiptId, "receipt_id");
        var register = CheckSessionRegisterId(context, request.RegisterId, requireBound: true);
        var original = RequiredId(request.OriginalReceiptId, "original_receipt_id");
        var epoch = RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        if (request.EgaisConfirmation is null || request.EgaisTerminalOperationId.Length != 0)
        {
            throw Invalid("The EGAIS return requires scanned marks and fiscal document details.");
        }
        ValidateEgaisReturnConfirmation(request.EgaisConfirmation);
        var lines = ParseRegisterSaleLines(request.Lines);
        var token = context.CancellationToken;
        if (await inventory.FindEgaisReturnChequeAsync(actor, id, register, epoch, token) is { } known)
        {
            known.RequireSameRequest(request);
            return known.Cheque;
        }

        var connection = await inventory.FindEgaisReturnConnectionAsync(original, register, epoch, token);
        var destination = await egaisTransport.ResolveAsync(connection, token);
        var sending = await inventory.StartEgaisReturnChequeAsync(actor, id, register, original, epoch, request, lines, destination, token);
        if (sending.Document is null)
        {
            return sending.Cheque;
        }
        var response = await egaisTransport.SendAsync(connection, id, sending.Document);
        return await inventory.FinishEgaisReturnChequeAsync(actor, id, register, response);
    }

    [Authorize(Roles = "admin,cashier")]
    public override async Task<EgaisReturnCheque> GetEgaisReturnCheque(GetEgaisReturnChequeRequest request, ServerCallContext context)
    {
        var existing = await inventory.FindEgaisReturnChequeAsync(Actor(context), RequiredId(request.ReceiptId, "receipt_id"),
            CheckSessionRegisterId(context, request.RegisterId, requireBound: true),
            RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required."), context.CancellationToken);
        return existing?.Cheque ?? throw new RpcException(new Status(StatusCode.NotFound, "The EGAIS return does not exist."));
    }

    private static void ValidateEgaisReturnConfirmation(RegisterEgaisReturnConfirmation? proof)
    {
        if (proof is null)
        {
            return;
        }
        if (proof.FiscalShiftNumber <= 0 || proof.FiscalDocumentNumber is <= 0 or >= PostgresInventory.FirstEgaisCancellationNumber
            || proof.FiscalRegisterNumber.Length is 0 or > 50
            || proof.FiscalRegisterNumber.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')
            || proof.Marks.Any(mark => mark.Code != mark.Code.Trim()))
        {
            throw Invalid("The return needs valid fiscal coordinates and marks.");
        }
        EgaisScans(proof.Marks, requireProduct: true);
    }
}
