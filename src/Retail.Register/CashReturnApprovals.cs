using System.Security.Cryptography;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    public static ApproveRegisterReturnRequest ReturnApprovalRequest(Guid id, CashReturnSource source, string cashierId,
        IReadOnlyCollection<CashReturnQuantity> requested)
    {
        var lines = source.Quote(requested);
        var original = source.Receipt;
        var body = new SubmitRegisterReturnRequest
        {
            ReceiptId = id.ToString(), RegisterId = original.RegisterId.ToString(), OriginalReceiptId = original.Id.ToString(),
            CacheEpoch = original.CatalogEpoch
        };
        CashReturnPricing.WriteAmounts(body, lines);
        CashReturnPricing.WriteMarkingCodes(body, lines);
        if (original.TerminalOperationId is { } card)
        {
            body.CardRefund = CashReturnPricing.CardRefund(id, card, body.TotalKopecks);
        }
        body.Lines.AddRange(lines.OrderBy(line => Guid.Parse(line.Product.Id)).Select(line => new SaleLine
        {
            ProductId = line.Product.Id, QuantityMilli = line.QuantityMilli
        }));
        return new ApproveRegisterReturnRequest { CashierId = cashierId, Receipt = body };
    }

    public static ApproveRegisterReturnRequest ReturnApprovalRequest(CashReceipt receipt)
    {
        var body = receipt.ToReturnRequest();
        body.EgaisTerminalOperationId = "";
        CashReturnPricing.WriteAmounts(body, receipt.Lines);
        var sorted = body.Lines.OrderBy(line => Guid.Parse(line.ProductId)).ToArray();
        body.Lines.Clear();
        body.Lines.AddRange(sorted);
        return new ApproveRegisterReturnRequest { CashierId = receipt.CashierId, Receipt = body };
    }

    public CashReceipt? FindUnapprovedCashReturn(string origin, string cashierId)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT s.receipt FROM cash_sale AS s
            WHERE s.server = $server AND s.cashier_id = $cashier
                AND s.return_of IS NOT NULL AND s.journal_sequence IS NULL
                AND NOT EXISTS (SELECT 1 FROM cash_return_approval WHERE receipt_id = s.receipt_id)
            ORDER BY s.sequence LIMIT 1;
            """, ("$server", origin), ("$cashier", cashierId));
        return query.ExecuteScalar() is byte[] data ? System.Text.Json.JsonSerializer.Deserialize<CashReceipt>(data) : null;
    }

    public void AttachCashReturnApproval(Guid id, string origin, string cashierId, RegisterReturnApproval approval,
        RegisterSession? session = null)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var receipt = ReadCashReceipt(connection, transaction, id);
        if (receipt?.OriginalReceiptId is null || receipt.Origin != origin || receipt.CashierId != cashierId)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }

        RequireCashReturnApproval(receipt, approval);
        if (ReadCashReturnApproval(connection, transaction, id) is { } existing)
        {
            if (!existing.Equals(approval))
            {
                throw new CashReturnException(CashReturnError.Conflict);
            }
        }
        else
        {
            var payload = receipt.ToReturnRequest(approval.Id).ToByteArray();
            using var send = CashSaleCommand(connection, transaction, """
                UPDATE cash_sale SET event = $event, event_sha256 = $checksum, last_rejection = NULL
                WHERE receipt_id = $id AND journal_sequence IS NULL;
                """, ("$id", id.ToString()), ("$event", payload), ("$checksum", SHA256.HashData(payload)));
            if (send.ExecuteNonQuery() != 1)
            {
                throw new CashReturnException(CashReturnError.Conflict);
            }

            SaveCashReturnApproval(connection, transaction, id, approval);
            SaveCashReceiptProof(connection, transaction, id, receipt.Marking is null ? session?.SignReceipt(receipt, payload) : null);
        }

        transaction.Commit();
    }

    public RegisterReturnApproval? FindCashReturnApproval(Guid id)
    {
        using var connection = Open();
        return ReadCashReturnApproval(connection, null, id);
    }

    private static void RequireCashReturnApproval(CashReceipt receipt, RegisterReturnApproval approval)
    {
        var expected = ReturnApprovalRequest(receipt);
        if (!Guid.TryParseExact(approval.Id, "D", out _) || !Guid.TryParseExact(approval.ManagerId, "D", out _)
            || approval.ManagerId == expected.CashierId || string.IsNullOrWhiteSpace(approval.ManagerLogin)
            || approval.CashierId != expected.CashierId || !expected.Receipt.Equals(approval.Receipt))
        {
            throw new CashReturnException(CashReturnError.ApprovalRequired);
        }
    }

    private static RegisterReturnApproval? ReadCashReturnApproval(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var query = CashSaleCommand(connection, transaction, "SELECT approval FROM cash_return_approval WHERE receipt_id = $id;",
            ("$id", id.ToString()));
        return query.ExecuteScalar() is byte[] data ? RegisterReturnApproval.Parser.ParseFrom(data) : null;
    }

    private static void SaveCashReturnApproval(SqliteConnection connection, SqliteTransaction transaction, Guid id,
        RegisterReturnApproval approval)
    {
        using var save = CashSaleCommand(connection, transaction, """
            INSERT INTO cash_return_approval(receipt_id, approval) VALUES ($id, $approval);
            """, ("$id", id.ToString()), ("$approval", approval.ToByteArray()));
        save.ExecuteNonQuery();
    }
}
