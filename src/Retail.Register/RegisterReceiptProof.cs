using System.Security.Cryptography;
using Retail.Sync;

namespace Retail.Register;

internal sealed record RegisterReceiptProof(string KeyId, byte[] Signature);

public sealed partial class RegisterSession
{
    private readonly byte[]? _receiptKey;
    private bool CanRelayReceipts => _receiptKey is not null && _offlineTicket is { ReceiptKeyId.Length: > 0 };

    internal RegisterReceiptProof? SignReceipt(CashReceipt receipt, byte[] payload)
    {
        if (_receiptKey is null || _offlineTicket is not { ReceiptKeyId.Length: > 0 } ticket)
        {
            return null;
        }

        if (receipt.Origin != Origin || receipt.RegisterId != _registerId || receipt.CashierId != User.Id)
        {
            throw new InvalidDataException("A register session can only sign its own receipts.");
        }

        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(_receiptKey, out _);
        var digest = RegisterReceiptSignature.Digest(Guid.Parse(ticket.ReceiptKeyId), receipt.OriginalReceiptId.HasValue, payload);
        return new RegisterReceiptProof(ticket.ReceiptKeyId, key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    public Task<CashReceipt> SaveCashSaleAsync(StockCache cache, SaleBasket basket, string warehouse,
        long cashReceived, IFiscalShiftDevice device, CancellationToken token) => basket.HasMarkingCodes
        ? SaveMarkedCashSaleAsync(cache, basket, warehouse, cashReceived, device, token)
        : cache.SaveCashSaleCoreAsync(basket, warehouse, User, cashReceived, device, this, 0, token);

    public Task FiscalizeCashSalesAsync(StockCache cache, ICashFiscalDevice device, CancellationToken token) =>
        cache.FiscalizePendingCashSalesAsync(Origin, User.Id, device, CanRelayReceipts, token, this);

    public Task ReconcilePreviousCardPaymentsAsync(StockCache cache, ICardTerminal terminal, CancellationToken token) =>
        CanRelayReceipts ? cache.ReconcilePreviousCardPaymentsAsync(Origin, User.Id, terminal, token) : Task.CompletedTask;
}
