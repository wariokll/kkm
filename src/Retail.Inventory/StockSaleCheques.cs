using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    [Authorize(Roles = "admin,cashier")]
    public override async Task<EgaisSaleCheque> SubmitEgaisSaleCheque(SubmitEgaisSaleChequeRequest request, ServerCallContext context)
    {
        var receipt = RequiredId(request.ReceiptId, "receipt_id");
        var register = CheckSessionRegisterId(context, request.RegisterId, requireBound: true);
        var reservation = RequiredId(request.ReservationId, "reservation_id");
        var epoch = RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        if (request.FiscalShiftNumber <= 0 || request.FiscalDocumentNumber is <= 0 or >= PostgresInventory.FirstEgaisCancellationNumber
            || request.Pricing is null
            || request.FiscalRegisterNumber.Length is 0 or > 50
            || request.FiscalRegisterNumber.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        {
            throw Invalid("Fiscal register, shift, document number and receipt prices are required.");
        }

        var actor = Actor(context);
        var token = context.CancellationToken;
        var existing = await inventory.FindEgaisSaleChequeAsync(actor, receipt, register, reservation, epoch, token);
        if (existing is not null)
        {
            existing.RequireSameRequest(request);
            return existing.Cheque;
        }

        var destination = await egaisTransport.ResolveAsync(request.Connection, token);
        var sending = await inventory.StartEgaisSaleChequeAsync(actor, receipt, register, reservation, epoch, request, destination, token);
        if (sending.Document is null)
        {
            return sending.Cheque;
        }
        var result = await egaisTransport.SendAsync(request.Connection, reservation, sending.Document);
        return await inventory.FinishEgaisSaleChequeAsync(actor, receipt, register, reservation, result);
    }

    [Authorize(Roles = "admin,cashier")]
    public override async Task<EgaisSaleCheque> GetEgaisSaleCheque(GetEgaisSaleChequeRequest request, ServerCallContext context)
    {
        var existing = await inventory.FindEgaisSaleChequeAsync(Actor(context), RequiredId(request.ReceiptId, "receipt_id"),
            CheckSessionRegisterId(context, request.RegisterId, requireBound: true), RequiredId(request.ReservationId, "reservation_id"),
            RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required."), context.CancellationToken);
        return existing?.Cheque ?? throw new RpcException(new Status(StatusCode.NotFound, "The EGAIS cheque does not exist."));
    }

    [Authorize(Roles = "admin,cashier")]
    public override async Task<EgaisSaleCheque> CancelEgaisSaleCheque(CancelEgaisSaleChequeRequest request, ServerCallContext context)
    {
        var actor = Actor(context);
        var receipt = RequiredId(request.ReceiptId, "receipt_id");
        var register = CheckSessionRegisterId(context, request.RegisterId, requireBound: true);
        var reservation = RequiredId(request.ReservationId, "reservation_id");
        var epoch = RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        var token = context.CancellationToken;
        var existing = await inventory.FindEgaisSaleChequeAsync(actor, receipt, register, reservation, epoch, token)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "The EGAIS cheque does not exist."));
        existing.RequireSameFiscalSlot(request);
        if (existing.Cheque.CancellationStatus != EgaisSaleChequeStatus.Unspecified)
        {
            return existing.Cheque;
        }
        var source = SubmitEgaisSaleChequeRequest.Parser.ParseFrom(existing.Request).Connection;
        var destination = egaisTransport.ResolveCancellation(source);
        var sending = await inventory.StartEgaisSaleCancellationAsync(actor, receipt, register, reservation, epoch, request, destination, token);
        if (sending.Document is null)
        {
            return sending.Cheque;
        }
        var result = await egaisTransport.SendAsync(source, sending.CancellationId, sending.Document);
        return await inventory.FinishEgaisSaleCancellationAsync(actor, receipt, register, reservation, result);
    }
}
