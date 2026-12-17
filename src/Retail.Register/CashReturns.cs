using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using static Retail.Pricing.RegisterLinePricing;

namespace Retail.Register;

public sealed record CashReturnQuantity(string ProductId, long QuantityMilli, IReadOnlyList<string>? EgaisMarks = null,
    IReadOnlyList<string>? MarkingCodes = null);

public sealed record CashReturnItem(BasketLine Original, long ReturnedMilli, IReadOnlyList<string>? AvailableEgaisMarks = null,
    IReadOnlyList<string>? AvailableMarkingCodes = null)
{
    public long AvailableMilli => Original.QuantityMilli - ReturnedMilli;
}

public sealed record CashReturnSource(CashReceipt Receipt, IReadOnlyList<CashReturnItem> Items)
{
    public IReadOnlyList<BasketLine> Quote(IReadOnlyCollection<CashReturnQuantity> requested) =>
        CashReturnPricing.Quote(Items, requested);
}

public enum CashReturnError
{
    OriginalUnavailable,
    InvalidQuantity,
    ExceedsRemaining,
    Conflict,
    CatalogChanged,
    ApprovalRequired,
    CardRefundRequired,
    CardRefundPending,
    InvalidEgaisMarks,
    EgaisApprovalRequired,
    InvalidMarkingCodes,
    MarkedRefundRequiresCash
}

public sealed class CashReturnException(CashReturnError error) : Exception(error.ToString())
{
    public CashReturnError Error { get; } = error;
}

internal static class CashReturnPricing
{
    internal static CashReturnSource Source(CashReceipt original, IEnumerable<CashReceipt> previous)
    {
        var returnedLines = previous.SelectMany(receipt => receipt.Lines).ToArray();
        var returned = returnedLines.GroupBy(line => line.Product.Id)
            .ToDictionary(group => group.Key, group => group.Sum(line => line.QuantityMilli), StringComparer.Ordinal);
        var returnedMarks = returnedLines.SelectMany(line => line.EgaisMarks ?? []).ToHashSet(StringComparer.Ordinal);
        var returnedCodes = returnedLines.SelectMany(line => line.MarkingCodes ?? []).Select(mark => mark.Code).ToHashSet(StringComparer.Ordinal);
        return new CashReturnSource(original, original.Lines
            .Select(line => new CashReturnItem(line, returned.GetValueOrDefault(line.Product.Id),
                line.EgaisMarks?.Where(mark => !returnedMarks.Contains(mark)).ToArray(),
                line.MarkingCodes?.Select(mark => mark.Code).Where(code => !returnedCodes.Contains(code)).ToArray())).ToArray());
    }

    internal static IReadOnlyList<BasketLine> Quote(IReadOnlyList<CashReturnItem> items, IReadOnlyCollection<CashReturnQuantity> requested)
    {
        var quantities = new Dictionary<string, CashReturnQuantity>(StringComparer.Ordinal);
        foreach (var selection in requested)
        {
            if (selection.QuantityMilli <= 0 || !quantities.TryAdd(selection.ProductId, selection))
            {
                throw new CashReturnException(CashReturnError.InvalidQuantity);
            }
        }

        if (quantities.Count == 0)
        {
            throw new CashReturnException(CashReturnError.InvalidQuantity);
        }

        var lines = new List<BasketLine>();
        foreach (var item in items)
        {
            var line = item.Original;
            if (!quantities.Remove(line.Product.Id, out var selected))
            {
                continue;
            }

            var quantity = selected.QuantityMilli;
            var step = line.Product.QuantityDecimals switch { 0 => 1000, 1 => 100, 2 => 10, _ => 1 };
            if (quantity % step != 0)
            {
                throw new CashReturnException(CashReturnError.InvalidQuantity);
            }

            if (quantity > item.AvailableMilli)
            {
                throw new CashReturnException(CashReturnError.ExceedsRemaining);
            }

            if (line.EgaisMarks is { Count: > 0 } sourceMarks)
            {
                var marks = selected.EgaisMarks?.ToHashSet(StringComparer.Ordinal);
                if (marks is null || item.AvailableEgaisMarks is null || marks.Count != selected.EgaisMarks!.Count
                    || quantity != marks.Count * 1000L || marks.Except(item.AvailableEgaisMarks, StringComparer.Ordinal).Any())
                {
                    throw new CashReturnException(CashReturnError.InvalidEgaisMarks);
                }
                var amount = EgaisReturnedAmounts(line.TotalKopecks, line.VatKopecks, line.DiscountKopecks, sourceMarks, marks);
                lines.Add(line with
                {
                    QuantityMilli = quantity, TotalKopecks = amount.Total, VatKopecks = amount.Vat, DiscountKopecks = amount.Discount,
                    BonusPaymentKopecks = 0, EgaisMarks = marks.OrderBy(mark => mark, StringComparer.Ordinal).ToArray()
                });
                continue;
            }
            if (selected.EgaisMarks is { Count: > 0 })
            {
                throw new CashReturnException(CashReturnError.InvalidEgaisMarks);
            }

            if (line.MarkingCodes is { Count: > 0 } sourceCodes)
            {
                var codes = selected.MarkingCodes?.ToHashSet(StringComparer.Ordinal);
                if (codes is null || item.AvailableMarkingCodes is null || codes.Count != selected.MarkingCodes!.Count
                    || quantity != codes.Count * 1000L || codes.Except(item.AvailableMarkingCodes, StringComparer.Ordinal).Any())
                {
                    throw new CashReturnException(CashReturnError.InvalidMarkingCodes);
                }
                var amount = MarkedReturnedAmounts(line.TotalKopecks, line.VatKopecks, line.DiscountKopecks,
                    sourceCodes.Select(code => code.Code).ToArray(), codes);
                lines.Add(line with
                {
                    QuantityMilli = quantity, TotalKopecks = amount.Total, VatKopecks = amount.Vat, DiscountKopecks = amount.Discount,
                    BonusPaymentKopecks = 0, MarkingCodes = sourceCodes.Where(code => codes.Contains(code.Code)).ToArray()
                });
                continue;
            }
            if (selected.MarkingCodes is { Count: > 0 })
            {
                throw new CashReturnException(CashReturnError.InvalidMarkingCodes);
            }

            var before = Portion(line.TotalKopecks, item.ReturnedMilli, line.QuantityMilli);
            var after = Portion(line.TotalKopecks, item.ReturnedMilli + quantity, line.QuantityMilli);
            lines.Add(line with
            {
                QuantityMilli = quantity,
                TotalKopecks = after - before,
                VatKopecks = Portion(line.VatKopecks, after, line.TotalKopecks)
                    - Portion(line.VatKopecks, before, line.TotalKopecks),
                DiscountKopecks = Portion(line.DiscountKopecks, item.ReturnedMilli + quantity, line.QuantityMilli)
                    - Portion(line.DiscountKopecks, item.ReturnedMilli, line.QuantityMilli),
                BonusPaymentKopecks = Portion(line.BonusPaymentKopecks, after, line.TotalKopecks)
                    - Portion(line.BonusPaymentKopecks, before, line.TotalKopecks)
            });
        }

        if (quantities.Count != 0)
        {
            throw new CashReturnException(CashReturnError.InvalidQuantity);
        }

        return lines;
    }

    internal static void WriteAmounts(SubmitRegisterReturnRequest request, IReadOnlyCollection<BasketLine> lines)
    {
        request.TotalKopecks = lines.Sum(line => line.TotalKopecks);
        request.VatKopecks = lines.Sum(line => line.VatKopecks);
        var discount = lines.Sum(line => line.DiscountKopecks);
        if (discount > 0)
        {
            request.DiscountKopecks = discount;
        }
        var bonusPayment = lines.Sum(line => line.BonusPaymentKopecks);
        if (bonusPayment > 0)
        {
            request.BonusPaymentKopecks = bonusPayment;
        }
    }

    internal static void WriteMarkingCodes(SubmitRegisterReturnRequest request, IReadOnlyCollection<BasketLine> lines) =>
        request.MarkingCodes.AddRange(lines.SelectMany(line => (line.MarkingCodes ?? []).Select(mark =>
            new RegisterMarkingCode { ProductId = line.Product.Id, DataMatrix = mark.Code }))
            .OrderBy(mark => mark.DataMatrix, StringComparer.Ordinal));

    internal static void ValidateFiscalReturn(CashReceipt original, IEnumerable<CashReceipt> previous, CashReceipt receipt)
    {
        var expected = Source(original, previous)
            .Quote(receipt.Lines.Select(line => new CashReturnQuantity(line.Product.Id, line.QuantityMilli, line.EgaisMarks,
                line.MarkingCodes?.Select(code => code.Code).ToArray())).ToArray());
        if (!JsonSerializer.SerializeToUtf8Bytes(expected).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.Lines))
            || receipt.TotalKopecks != expected.Sum(line => line.TotalKopecks)
            || receipt.VatKopecks != expected.Sum(line => line.VatKopecks)
            || receipt.CashReceivedKopecks != 0 || receipt.ChangeKopecks != 0)
        {
            throw new CashReturnException(CashReturnError.Conflict);
        }
    }

    internal static RegisterCardRefund CardRefund(Guid id, Guid original, long amount) =>
        new() { OperationId = id.ToString(), OriginalOperationId = original.ToString(), AmountKopecks = amount };
}

public sealed partial class StockCache
{
    public CashReturnSource? FindCashReturnSource(string origin, string receiptNumber)
    {
        var number = receiptNumber.Trim().ToLowerInvariant();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var query = CashSaleCommand(connection, transaction, """
            SELECT s.receipt FROM cash_sale AS s
            JOIN cash_sale_fiscal AS f ON f.receipt_id = s.receipt_id AND f.confirmation IS NOT NULL
            WHERE s.server = $server AND s.return_of IS NULL
                AND (s.receipt_id = $id OR (length($id) = 12 AND substr(s.receipt_id, -12) = $id))
            LIMIT 2;
            """, ("$server", origin), ("$id", number));
        CashReceipt original;
        using (var row = query.ExecuteReader())
        {
            if (!row.Read())
            {
                return null;
            }

            original = JsonSerializer.Deserialize<CashReceipt>(row.GetFieldValue<byte[]>(0))!;
            if (row.Read())
            {
                return null;
            }
        }

        return CashReturnPricing.Source(original, ReadSavedReturns(connection, transaction, original.Id));
    }

    public async Task<CashReceipt> SaveCashReturnAsync(Guid id, Guid originalId, string origin, User cashier,
        IReadOnlyCollection<CashReturnQuantity> requested, RegisterReturnApproval approval, IFiscalShiftDevice device,
        CancellationToken token, RegisterSession? session = null) =>
        (await PrepareReturnAsync(id, originalId, origin, cashier, requested, approval, device, card: false, token, session)
            .ConfigureAwait(false)).Receipt;

    public async Task<CardSaleOutcome> RefundByCardAsync(Guid id, Guid originalId, string origin, User cashier,
        IReadOnlyCollection<CashReturnQuantity> requested, RegisterReturnApproval approval, IFiscalShiftDevice device,
        ICardTerminal terminal, CancellationToken token, RegisterSession? session = null)
    {
        var (receipt, pending) = await PrepareReturnAsync(id, originalId, origin, cashier, requested, approval, device,
            card: true, token, session).ConfigureAwait(false);
        if (!pending)
        {
            return new CardSaleOutcome(CardPaymentStatus.Approved, receipt);
        }

        var result = await terminal.PayAsync(ToCardRequest(receipt), token).ConfigureAwait(false);
        return FinishCardSale(receipt, result, token);
    }

    private async Task<(CashReceipt Receipt, bool Pending)> PrepareReturnAsync(Guid id, Guid originalId, string origin, User cashier,
        IReadOnlyCollection<CashReturnQuantity> requested, RegisterReturnApproval approval, IFiscalShiftDevice device,
        bool card, CancellationToken token, RegisterSession? session)
    {
        if (id.Version != 7 || !Guid.TryParseExact(cashier.Id, "D", out _)
            || !(cashier.Roles.Contains("admin") || cashier.Roles.Contains("cashier")))
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }

        token.ThrowIfCancellationRequested();
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = card ? ReadPendingCardSale(connection, transaction, origin, cashier.Id) : null;
        if (pending is not null && pending.Receipt.Id != id)
        {
            throw new CashReturnException(CashReturnError.CardRefundPending);
        }

        var existing = ReadCashReceipt(connection, transaction, id);
        var known = existing ?? pending?.Receipt;
        if (known is not null)
        {
            if (known.Origin != origin || known.OriginalReceiptId != originalId || known.CashierId != cashier.Id
                || known.OriginalTerminalOperationId.HasValue != card
                || !MatchesReturnSelection(known.Lines, requested))
            {
                throw new CashReturnException(CashReturnError.Conflict);
            }

            RequireCashReturnApproval(known, approval);
            if ((existing is null ? pending?.ReturnApproval : ReadCashReturnApproval(connection, transaction, id))?.Equals(approval) != true)
            {
                throw new CashReturnException(CashReturnError.Conflict);
            }

            transaction.Commit();
            return (known, existing is null);
        }

        RequireNoPendingEgaisPayment(connection, transaction);
        var original = ReadCashReceipt(connection, transaction, originalId);
        if (original is null || original.Origin != origin || original.OriginalReceiptId is not null
            || ReadFiscalConfirmation(connection, transaction, originalId) is null)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }
        if (original.TerminalOperationId.HasValue != card)
        {
            throw new CashReturnException(card ? CashReturnError.OriginalUnavailable : CashReturnError.CardRefundRequired);
        }
        if (card)
        {
            using var earlier = CashSaleCommand(connection, transaction, """
                SELECT 1 FROM cash_sale WHERE return_of = $id AND journal_sequence IS NULL LIMIT 1;
                """, ("$id", originalId.ToString()));
            if (earlier.ExecuteScalar() is not null)
            {
                throw new CashReturnException(CashReturnError.CardRefundPending);
            }
        }

        var catalog = ReadCatalogCursor(connection, transaction, origin);
        if (!catalog.Ready || catalog.Epoch != original.CatalogEpoch)
        {
            throw new CashReturnException(CashReturnError.CatalogChanged);
        }

        var lines = CashReturnPricing.Source(original, ReadSavedReturns(connection, transaction, originalId)).Quote(requested).ToArray();
        if (lines.Any(line => line.EgaisMarks is { Count: > 0 }))
        {
            throw new CashReturnException(CashReturnError.EgaisApprovalRequired);
        }
        var marked = original.Marking is not null;
        if (marked && (card || device is not IMarkingFiscalDevice))
        {
            throw new CashReturnException(CashReturnError.MarkedRefundRequiresCash);
        }
        if (marked && lines.All(line => line.MarkingCodes is not { Count: > 0 }))
        {
            throw new CashReturnException(CashReturnError.InvalidMarkingCodes);
        }
        var total = lines.Sum(line => line.TotalKopecks);
        var openShift = marked && device is IMarkingFiscalDevice markingDevice
            ? markingDevice.GetOpenShiftForMarkedPaymentAsync(token) : device.GetOpenShiftForPaymentAsync(token);
        var shift = await openShift.ConfigureAwait(false)
            ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
        if (original.Marking is { } sourceMarking && shift.DeviceId != sourceMarking.DeviceId)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }
        var cash = card ? 0 : total - lines.Sum(line => line.BonusPaymentKopecks);
        if (cash > 0)
        {
            var drawerBalance = await device.ReadDrawerBalanceAsync(shift.Id, new FiscalOperator(Guid.Parse(cashier.Id), cashier.Login), token)
                .ConfigureAwait(false);
            if (cash + ReadReservedRefunds(connection, transaction, shift.Id) > drawerBalance)
            {
                throw new FiscalShiftException(FiscalShiftError.InsufficientDrawerCash);
            }
        }

        var receipt = new CashReceipt(id, original.RegisterId, origin, original.CatalogEpoch, original.WarehouseId,
            original.PriceTypeId, cashier.Id, cashier.Login, DateTimeOffset.UtcNow, lines, total,
            lines.Sum(line => line.VatKopecks), 0, 0, shift.Id, original.Id,
            TerminalOperationId: card ? id : null, OriginalTerminalOperationId: original.TerminalOperationId,
            Marking: marked && Guid.TryParseExact(approval.Id, "D", out var approvalId)
                ? new CashMarkingAuthorization(approvalId, shift.DeviceId) : null);
        RequireCashReturnApproval(receipt, approval);
        if (card)
        {
            var proof = session?.SignReceipt(receipt, receipt.ToReturnRequest(approval.Id).ToByteArray());
            StorePendingCardRefund(connection, transaction, receipt, approval, proof);
        }
        else
        {
            WriteApprovedReturn(connection, transaction, receipt, approval, session);
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return (receipt, card);
    }

    private static bool MatchesReturnSelection(IReadOnlyCollection<BasketLine> saved, IReadOnlyCollection<CashReturnQuantity> requested) =>
        saved.Count == requested.Count && saved.OrderBy(line => line.Product.Id, StringComparer.Ordinal)
            .Zip(requested.OrderBy(line => line.ProductId, StringComparer.Ordinal)).All(pair =>
                pair.First.Product.Id == pair.Second.ProductId && pair.First.QuantityMilli == pair.Second.QuantityMilli
                && pair.Second.EgaisMarks is null
                && (pair.First.MarkingCodes ?? []).Select(code => code.Code).Order(StringComparer.Ordinal)
                    .SequenceEqual((pair.Second.MarkingCodes ?? []).Order(StringComparer.Ordinal), StringComparer.Ordinal));

    private static void WriteApprovedReturn(SqliteConnection connection, SqliteTransaction transaction, CashReceipt receipt,
        RegisterReturnApproval approval, RegisterSession? session = null, RegisterReceiptProof? pendingProof = null)
    {
        WriteCashReceipt(connection, transaction, receipt, JsonSerializer.SerializeToUtf8Bytes(receipt), approval.Id,
            receipt.Marking is null ? session : null, pendingProof);
        SaveCashReturnApproval(connection, transaction, receipt.Id, approval);
        using var retire = CashSaleCommand(connection, transaction, "DELETE FROM pending_cash_return_approval WHERE receipt_id = $id;",
            ("$id", receipt.Id.ToString()));
        retire.ExecuteNonQuery();
        if (receipt.CashTotalKopecks == 0)
        {
            using var confirm = CashSaleCommand(connection, transaction, """
                UPDATE cash_sale SET refund_paid_at = $now WHERE receipt_id = $id;
                """, ("$now", receipt.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$id", receipt.Id.ToString()));
            confirm.ExecuteNonQuery();
        }
    }

    public CashReceipt? FindPendingRefundPayout(string origin, string cashierId)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT s.receipt FROM cash_sale AS s
            JOIN cash_sale_fiscal AS f ON f.receipt_id = s.receipt_id AND f.confirmation IS NOT NULL
            WHERE s.server = $server AND s.cashier_id = $cashier
                AND s.return_of IS NOT NULL AND s.refund_paid_at IS NULL
                AND (s.journal_sequence IS NOT NULL OR EXISTS (SELECT 1 FROM cash_return_approval WHERE receipt_id = s.receipt_id))
            ORDER BY s.sequence LIMIT 1;
            """, ("$server", origin), ("$cashier", cashierId));
        return query.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<CashReceipt>(data) : null;
    }

    public void ConfirmRefundPayout(Guid id, string origin, string cashierId)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var command = CashSaleCommand(connection, null, """
            UPDATE cash_sale SET refund_paid_at = COALESCE(refund_paid_at, $now)
            WHERE receipt_id = $id AND server = $server AND cashier_id = $cashier AND return_of IS NOT NULL
              AND (journal_sequence IS NOT NULL OR EXISTS (SELECT 1 FROM cash_return_approval WHERE receipt_id = $id))
              AND EXISTS (SELECT 1 FROM cash_sale_fiscal WHERE receipt_id = $id AND confirmation IS NOT NULL);
            """, ("$now", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            ("$id", id.ToString()), ("$server", origin), ("$cashier", cashierId));
        if (command.ExecuteNonQuery() != 1)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }
    }

    private static List<CashReceipt> ReadSavedReturns(SqliteConnection connection, SqliteTransaction transaction, Guid originalId)
    {
        using var query = CashSaleCommand(connection, transaction,
            "SELECT receipt FROM cash_sale WHERE return_of = $id;", ("$id", originalId.ToString()));
        using var rows = query.ExecuteReader();
        var receipts = new List<CashReceipt>();
        while (rows.Read())
        {
            receipts.Add(JsonSerializer.Deserialize<CashReceipt>(rows.GetFieldValue<byte[]>(0))!);
        }

        return receipts;
    }

    private static decimal ReadReservedRefunds(SqliteConnection connection, SqliteTransaction transaction, Guid shiftId)
    {
        using var query = CashSaleCommand(connection, transaction, """
            SELECT s.receipt FROM cash_sale AS s JOIN cash_sale_fiscal AS f ON f.receipt_id = s.receipt_id
            WHERE s.return_of IS NOT NULL AND f.shift_id = $shift AND f.confirmation IS NULL;
            """, ("$shift", shiftId.ToString()));
        using var rows = query.ExecuteReader();
        decimal total = 0;
        while (rows.Read())
        {
            total += JsonSerializer.Deserialize<CashReceipt>(rows.GetFieldValue<byte[]>(0))!.CashTotalKopecks;
        }

        return total;
    }
}
