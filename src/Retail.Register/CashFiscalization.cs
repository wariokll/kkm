using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;
using System.Security.Cryptography;
using Retail.Sync;

namespace Retail.Register;

public sealed partial class StockCache
{
    public FiscalSaleConfirmation? FindFiscalConfirmation(Guid receiptId)
    {
        using var connection = Open();
        return ReadFiscalConfirmation(connection, null, receiptId);
    }

    public async Task<FiscalShiftReport> CloseCashShiftAsync(Guid shiftId, FiscalOperator actor, IFiscalShiftDevice device,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = Open();
        // Keep the cash database locked from checking the queue through closing the device shift.
        // Payment acquires the same lock before reading the open shift.
        using var transaction = connection.BeginTransaction(deferred: false);
        var current = await device.GetOpenShiftAsync(token).ConfigureAwait(false);
        if (current?.Id == shiftId)
        {
            using var pending = CashSaleCommand(connection, transaction, """
                SELECT EXISTS (SELECT 1 FROM cash_sale_fiscal AS fiscal
                    JOIN cash_sale AS sale ON sale.receipt_id = fiscal.receipt_id
                    WHERE (fiscal.shift_id = $id OR fiscal.shift_id IS NULL)
                      AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
                      AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
                      AND (fiscal.confirmation IS NULL OR (sale.return_of IS NOT NULL AND sale.refund_paid_at IS NULL)))
                    OR EXISTS (SELECT 1 FROM pending_card_sale WHERE shift_id = $id)
                    OR EXISTS (SELECT 1 FROM pending_egais_sale WHERE shift_id = $id)
                    OR EXISTS (SELECT 1 FROM pending_marking_cash_sale WHERE shift_id = $id)
                    OR EXISTS (SELECT 1 FROM cash_marked_cancellation WHERE shift_id = $id AND completed = 0)
                    OR EXISTS (SELECT 1 FROM pending_egais_return WHERE shift_id = $id);
                """, ("$id", shiftId.ToString()));
            if ((long)pending.ExecuteScalar()! != 0)
            {
                throw new FiscalShiftException(FiscalShiftError.PendingReceipts);
            }
        }

        var report = await device.CloseShiftAsync(shiftId, actor, token).ConfigureAwait(false);
        transaction.Commit();
        return report;
    }

    public Task FiscalizePendingCashSalesAsync(string origin, string cashierId, ICashFiscalDevice device,
        CancellationToken token) =>
        FiscalizePendingCashSalesAsync(origin, cashierId, device, includeOtherCashiers: false, token);

    internal async Task FiscalizePendingCashSalesAsync(string origin, string cashierId, ICashFiscalDevice device,
        bool includeOtherCashiers, CancellationToken token, RegisterSession? session = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var receipt = ReadNextFiscalReceipt(origin, cashierId, includeOtherCashiers);
            if (receipt is null)
            {
                return;
            }
            if (receipt.EgaisSale is not null)
            {
                await FiscalizeEgaisReceiptAsync(receipt, device, token).ConfigureAwait(false);
                continue;
            }
            if (receipt.Marking is not null)
            {
                await FiscalizeMarkedReceiptAsync(receipt, device, session, token).ConfigureAwait(false);
                continue;
            }
            var confirmation = await IssueFiscalReceiptAsync(receipt, device, token).ConfigureAwait(false);
            SaveFiscalConfirmation(confirmation);
        }
    }

    private async Task FiscalizeEgaisReceiptAsync(CashReceipt receipt, ICashFiscalDevice device, CancellationToken token)
    {
        if (device is not IEgaisFiscalDevice)
        {
            throw new InvalidDataException("This fiscal device does not support EGAIS checkout.");
        }
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!HasEgaisCancellation(connection, transaction, receipt.Id) && ReadFiscalConfirmation(connection, transaction, receipt.Id) is null)
        {
            var confirmation = await IssueFiscalReceiptAsync(receipt, device, token).ConfigureAwait(false);
            SaveFiscalConfirmation(connection, transaction, confirmation);
        }
        transaction.Commit();
    }

    private static async Task<FiscalSaleConfirmation> IssueFiscalReceiptAsync(CashReceipt receipt, ICashFiscalDevice device,
        CancellationToken token)
    {
        var confirmation = await device.FiscalizeSaleAsync(receipt, token).ConfigureAwait(false);
        if (confirmation.ReceiptId != receipt.Id || confirmation.DocumentNumber <= 0 || confirmation.DeviceId == Guid.Empty
            || receipt.ShiftId is { } shiftId && confirmation.ShiftId != shiftId
            || receipt.EgaisSale is { } egais && (confirmation.DeviceId != egais.FiscalDocument.DeviceId
                || confirmation.DocumentNumber != egais.FiscalDocument.DocumentNumber)
            || receipt.Marking is { } marking && confirmation.DeviceId != marking.DeviceId
            || confirmation.OriginalReceiptId != receipt.OriginalReceiptId)
        {
            throw new InvalidDataException("The fiscal document does not match the cash receipt.");
        }
        return confirmation;
    }

    private CashReceipt? ReadNextFiscalReceipt(string origin, string cashierId, bool includeOtherCashiers)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT sale.receipt, sale.cashier_id, sale.event, sale.event_sha256, approval.approval
            FROM cash_sale_fiscal AS fiscal INDEXED BY cash_fiscal_awaiting
            CROSS JOIN cash_sale AS sale ON sale.receipt_id = fiscal.receipt_id
            LEFT JOIN cash_return_approval AS approval ON sale.receipt_id = approval.receipt_id
            WHERE sale.server = $server AND sale.journal_sequence IS NULL AND fiscal.confirmation IS NULL
            AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
            AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
            AND (sale.cashier_id = $cashier OR ($relay AND EXISTS (
                SELECT 1 FROM cash_receipt_proof WHERE receipt_id = sale.receipt_id
            )))
            AND (sale.return_of IS NULL OR approval.receipt_id IS NOT NULL)
            AND NOT EXISTS (
                SELECT 1 FROM cash_sale_fiscal AS prior_fiscal INDEXED BY cash_fiscal_awaiting
                CROSS JOIN cash_sale AS prior ON prior_fiscal.receipt_id = prior.receipt_id
                WHERE prior.server = sale.server AND prior.journal_sequence IS NULL
                    AND prior.sequence < sale.sequence AND prior_fiscal.confirmation IS NULL
                    AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation cancelled WHERE cancelled.receipt_id = prior.receipt_id)
                    AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation cancelled WHERE cancelled.receipt_id = prior.receipt_id)
                    AND (prior.cashier_id = sale.cashier_id OR prior.return_of = sale.return_of)
            )
            ORDER BY sale.sequence LIMIT 1;
            """, ("$server", origin), ("$cashier", cashierId), ("$relay", includeOtherCashiers));
        using var row = query.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        var receipt = JsonSerializer.Deserialize<CashReceipt>(row.GetFieldValue<byte[]>(0))
            ?? throw new InvalidDataException("A pending cash receipt is missing.");
        if (row.GetString(1) != cashierId)
        {
            var storedEvent = row.GetFieldValue<byte[]>(2);
            var checksum = row.IsDBNull(3) ? null : row.GetFieldValue<byte[]>(3);
            var expected = receipt.OriginalReceiptId.HasValue
                ? receipt.ToReturnRequest(RegisterReturnApproval.Parser.ParseFrom(row.GetFieldValue<byte[]>(4)).Id).ToByteArray()
                : receipt.ToSaleRequest().ToByteArray();
            if (receipt.Origin != origin || receipt.CashierId != row.GetString(1)
                || !storedEvent.AsSpan().SequenceEqual(expected) || !SyncChecksum.MatchesReceipt(storedEvent, checksum))
            {
                throw new InvalidDataException("The saved receipt does not match the authorized register event.");
            }
        }

        return receipt;
    }


    private void SaveFiscalConfirmation(FiscalSaleConfirmation confirmation)
    {
        using var connection = Open();
        using var settings = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        settings.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        SaveFiscalConfirmation(connection, transaction, confirmation);
        transaction.Commit();
    }

    private async Task FiscalizeMarkedReceiptAsync(CashReceipt receipt, ICashFiscalDevice device, RegisterSession? session,
        CancellationToken token)
    {
        using var connection = Open();
        using var settings = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        settings.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!HasMarkedCancellation(connection, transaction, receipt.Id)
            && ReadFiscalConfirmation(connection, transaction, receipt.Id) is null)
        {
            var approval = receipt.OriginalReceiptId.HasValue
                ? ReadCashReturnApproval(connection, transaction, receipt.Id)
                    ?? throw new InvalidDataException("The marked return has no approval.")
                : null;
            var confirmation = await IssueFiscalReceiptAsync(receipt, device, token).ConfigureAwait(false);
            var payload = approval is null ? receipt.ToSaleRequest(confirmation).ToByteArray()
                : receipt.ToReturnRequest(approval.Id, confirmation).ToByteArray();
            using var update = CashSaleCommand(connection, transaction, """
                UPDATE cash_sale SET event = $event, event_sha256 = $checksum WHERE receipt_id = $id AND journal_sequence IS NULL;
                """, ("$event", payload), ("$checksum", SHA256.HashData(payload)), ("$id", receipt.Id.ToString()));
            if (update.ExecuteNonQuery() != 1)
            {
                throw new InvalidDataException("A marked receipt was posted before fiscal confirmation.");
            }
            SaveCashReceiptProof(connection, transaction, receipt.Id, session?.SignReceipt(receipt, payload));
            SaveFiscalConfirmation(connection, transaction, confirmation);
        }
        transaction.Commit();
    }

    private static void SaveFiscalConfirmation(SqliteConnection connection, SqliteTransaction transaction, FiscalSaleConfirmation confirmation)
    {
        var existing = ReadFiscalConfirmation(connection, transaction, confirmation.ReceiptId);
        if (existing is null)
        {
            using var update = CashSaleCommand(connection, transaction, """
                UPDATE cash_sale_fiscal SET confirmation = $confirmation WHERE receipt_id = $id AND confirmation IS NULL;
                """, ("$id", confirmation.ReceiptId.ToString()), ("$confirmation", JsonSerializer.SerializeToUtf8Bytes(confirmation)));
            if (update.ExecuteNonQuery() != 1)
            {
                throw new InvalidDataException("The fiscal confirmation has no pending cash receipt.");
            }
        }
        else if (existing != confirmation)
        {
            throw new InvalidDataException("The receipt already has a different fiscal confirmation.");
        }
        DeletePendingEgaisSale(connection, transaction, confirmation.ReceiptId);
        DeletePendingEgaisReturn(connection, transaction, confirmation.ReceiptId);
    }

    private static FiscalSaleConfirmation? ReadFiscalConfirmation(SqliteConnection connection, SqliteTransaction? transaction,
        Guid receiptId)
    {
        using var query = CashSaleCommand(connection, transaction,
            "SELECT confirmation FROM cash_sale_fiscal WHERE receipt_id = $id;", ("$id", receiptId.ToString()));
        return query.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<FiscalSaleConfirmation>(data) : null;
    }
}
