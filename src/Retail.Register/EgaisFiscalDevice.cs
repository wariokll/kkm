using Microsoft.Data.Sqlite;

namespace Retail.Register;

public sealed record EgaisFiscalDocument(Guid DeviceId, Guid ShiftId, string RegisterNumber, int ShiftNumber, int DocumentNumber);

public sealed record CashEgaisSale(Guid ReservationId, EgaisFiscalDocument FiscalDocument, string VerificationUrl = "", string Signature = "");

public interface IEgaisFiscalDevice : IFiscalShiftDevice
{
    Task<EgaisFiscalDocument> GetNextEgaisDocumentAsync(CancellationToken token);

    // Return true only if the device journal confirms the expected slot has not been issued.
    Task<bool> IsEgaisDocumentUnissuedAsync(CashReceipt receipt, CancellationToken token) => Task.FromResult(false);
}

public sealed partial class CashFiscalEmulator : IEgaisFiscalDevice
{
    public Task<bool> IsEgaisDocumentUnissuedAsync(CashReceipt receipt, CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, deviceId) =>
        {
            if (receipt.EgaisSale is not { } sale || ReadOpenShift(transaction, deviceId) is not { } shift
                || NextEgaisDocument(transaction, shift) != sale.FiscalDocument)
            {
                return false;
            }
            using var check = Command(transaction, "SELECT 1 FROM fiscal_emulator_sale WHERE receipt_id = $id;",
                ("$id", receipt.Id.ToString()));
            return check.ExecuteScalar() is null;
        }, token), token);

    public Task<EgaisFiscalDocument> GetNextEgaisDocumentAsync(CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, deviceId) =>
        {
            var shift = ReadOpenShift(transaction, deviceId) ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
            return NextEgaisDocument(transaction, shift);
        }, token), token);

    private static EgaisFiscalDocument NextEgaisDocument(SqliteTransaction transaction, FiscalShift shift)
    {
        using var next = Command(transaction, "SELECT COALESCE(max(document_number), 0) + 1 FROM fiscal_emulator_sale;");
        return new EgaisFiscalDocument(shift.DeviceId, shift.Id, shift.DeviceId.ToString("N"), checked((int)shift.Number),
            checked((int)(long)next.ExecuteScalar()!));
    }
}
