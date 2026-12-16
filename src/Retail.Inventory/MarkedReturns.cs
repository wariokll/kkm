using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Marking;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeMarkedReturnsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 32;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var schema = Command(transaction, """
            CREATE TABLE inventory_marked_return (
                receipt_id uuid PRIMARY KEY,
                original_receipt_id uuid NOT NULL REFERENCES inventory_marked_sale(receipt_id),
                fiscal_device_id uuid,
                fiscal_document_number bigint,
                UNIQUE (fiscal_device_id, fiscal_document_number)
            );
            CREATE UNIQUE INDEX inventory_marked_return_pending ON inventory_marked_return(original_receipt_id)
                WHERE fiscal_document_number IS NULL;
            INSERT INTO inventory_schema VALUES (32);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    private static async Task ReserveMarkedReturnAsync(NpgsqlTransaction transaction, Guid id, Guid original,
        SubmitRegisterReturnRequest receipt, SaleLineData[] lines, CancellationToken token)
    {
        await using var occupied = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1
                UNION ALL SELECT 1 FROM inventory_marked_sale WHERE receipt_id = $1
                UNION ALL SELECT 1 FROM inventory_egais_write_off_claim WHERE document_id = $1
                UNION ALL SELECT 1 FROM inventory_marked_sale_cancellation WHERE receipt_id = $1
                UNION ALL SELECT 1 FROM inventory_marking_write_off WHERE id = $1
                UNION ALL SELECT 1 FROM inventory_marked_return
                    WHERE original_receipt_id = $2 AND fiscal_document_number IS NULL);
            """, id, original);
        if (await occupied.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.FailedPrecondition, "A marked return from this receipt is already pending.");
        }
        await CheckMarkedReturnAsync(transaction, original, receipt, lines, token);
        await using var claim = Command(transaction, """
            INSERT INTO inventory_marked_return(receipt_id, original_receipt_id) VALUES ($1, $2);
            """, id, original);
        await claim.ExecuteNonQueryAsync(token);
    }

    private static async Task<RegisterReturnApproval?> FindPendingMarkedReturnApprovalAsync(NpgsqlTransaction transaction,
        Guid manager, Guid cashier, Guid original, SubmitRegisterReturnRequest receipt, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT approval.id, approval.manager_login, approval.request
            FROM inventory_marked_return AS pending
            JOIN inventory_register_return_approval AS approval USING (receipt_id)
            WHERE pending.original_receipt_id = $1 AND pending.fiscal_document_number IS NULL
                AND approval.manager_id = $2 AND approval.cashier_id = $3;
            """, original, manager, cashier);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }

        var stored = SubmitRegisterReturnRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(2));
        var expected = receipt.Clone();
        expected.ReceiptId = stored.ReceiptId;
        return expected.Equals(stored) ? ReturnApproval(row.GetGuid(0), manager, row.GetString(1), cashier, stored) : null;
    }

    private static async Task<SubmitRegisterSaleRequest> CheckMarkedReturnAsync(NpgsqlTransaction transaction, Guid original,
        SubmitRegisterReturnRequest receipt, SaleLineData[] lines, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT document.request FROM inventory_document AS document
            JOIN inventory_marked_sale AS marked ON marked.receipt_id = document.id
            WHERE document.id = $1 AND marked.fiscal_document_number IS NOT NULL;
            """, original);
        if (await lookup.ExecuteScalarAsync(token) is not byte[] originalBody)
        {
            throw Failure(StatusCode.FailedPrecondition, "The original receipt has no confirmed marked sale.");
        }
        var sale = SubmitRegisterSaleRequest.Parser.ParseFrom(originalBody);
        var originalCodes = sale.MarkingConfirmation.Marks.Select(mark => mark.Scan)
            .ToDictionary(mark => mark.DataMatrix, mark => Guid.Parse(mark.ProductId), StringComparer.Ordinal);
        var selected = receipt.MarkingCodes.ToLookup(mark => Guid.Parse(mark.ProductId));
        if (receipt.MarkingCodes.Any(mark => !originalCodes.TryGetValue(mark.DataMatrix, out var product)
                || product != Guid.Parse(mark.ProductId)) || selected.Any(group => !lines.Any(line => line.Product == group.Key)))
        {
            throw Failure(StatusCode.FailedPrecondition, "Return only the original marking codes for the corresponding products.");
        }
        var markedProducts = originalCodes.Values.ToHashSet();
        if (lines.Any(line => markedProducts.Contains(line.Product) && line.Quantity != selected[line.Product].Count() * 1000L))
        {
            throw Failure(StatusCode.FailedPrecondition, "Supply one original code for each returned marked package.");
        }

        var identities = ReturnedIdentities(receipt);
        await using var active = Command(transaction, """
            SELECT count(*) FROM inventory_marked_sale_code WHERE receipt_id = $1 AND identity = ANY($2);
            """, original, identities);
        if ((long)(await active.ExecuteScalarAsync(token))! != identities.Length)
        {
            throw Failure(StatusCode.FailedPrecondition, "A marking code has already been returned.");
        }

        var amounts = await ReadRegisterReturnAmountsAsync(transaction, original, sale, lines, null, token, receipt.MarkingCodes);
        if (receipt.TotalKopecks != amounts.Total || receipt.VatKopecks != amounts.Vat
            || receipt.DiscountKopecks != amounts.Discount || receipt.BonusPaymentKopecks != 0)
        {
            throw Failure(StatusCode.FailedPrecondition, "The refund amounts must match the original marked receipt.");
        }
        return sale;
    }

    private static async Task ApplyMarkedReturnAsync(NpgsqlTransaction transaction, Guid id, Guid original,
        SubmitRegisterReturnRequest receipt, SaleLineData[] lines, CancellationToken token)
    {
        await using var claim = Command(transaction, """
            SELECT 1 FROM inventory_marked_return WHERE receipt_id = $1 AND original_receipt_id = $2 AND fiscal_document_number IS NULL;
            """, id, original);
        if (await claim.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.FailedPrecondition, "The marked return has no pending approval.");
        }
        var sale = await CheckMarkedReturnAsync(transaction, original, receipt, lines, token);
        var fiscal = receipt.MarkingFiscal;
        var source = sale.MarkingConfirmation;
        if (fiscal.FiscalDeviceId != source.FiscalDeviceId || fiscal.FiscalDocumentNumber <= source.FiscalDocumentNumber)
        {
            throw Failure(StatusCode.FailedPrecondition, "The fiscal return must follow its original document on the same fiscal device.");
        }
        await RequireUnusedMarkingDocumentAsync(transaction, Guid.Parse(fiscal.FiscalDeviceId), fiscal.FiscalDocumentNumber, token);
        var selected = receipt.MarkingCodes.ToLookup(mark => Guid.Parse(mark.ProductId), mark => mark.DataMatrix);
        await ApplyReturnLotsAsync(transaction, id, original, customerReturn: true,
            lines.Where(line => !selected.Contains(line.Product)).ToArray(), token);

        var received = await ReadReceivedCodesAsync(transaction,
            source.Marks.Select(mark => MarkingDataMatrix.Identity(mark.Scan.DataMatrix)).ToArray(), token, soldOn: original);
        foreach (var lot in ReturnedIdentities(receipt).Where(received.ContainsKey).Select(identity => received[identity]).GroupBy(code => code.Lot))
        {
            await AddMovementAsync(transaction, id, lot.Key, lot.Count() * 1000L, token, identifiedMarking: true);
        }
        var codes = source.Marks.Where(mark => !received.ContainsKey(MarkingDataMatrix.Identity(mark.Scan.DataMatrix)))
            .ToLookup(mark => Guid.Parse(mark.Scan.ProductId), mark => mark.Scan.DataMatrix);
        foreach (var group in selected)
        {
            var returning = group.Where(code => !received.ContainsKey(MarkingDataMatrix.Identity(code))).ToHashSet(StringComparer.Ordinal);
            if (returning.Count == 0)
            {
                continue;
            }
            var originalCodes = codes[group.Key].ToArray();
            foreach (var allocation in await SelectMarkedReturnLotsAsync(transaction, original, group.Key, originalCodes, returning, token))
            {
                await AddMovementAsync(transaction, id, allocation.Lot, allocation.Quantity, token);
            }
        }
        await using var release = Command(transaction, """
            DELETE FROM inventory_marked_sale_code WHERE receipt_id = $1 AND identity = ANY($2);
            """, original, ReturnedIdentities(receipt));
        if (await release.ExecuteNonQueryAsync(token) != receipt.MarkingCodes.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "The codes must be returned atomically.");
        }
        await using var finish = Command(transaction, """
            UPDATE inventory_marked_return SET fiscal_device_id = $2, fiscal_document_number = $3 WHERE receipt_id = $1;
            """, id, Guid.Parse(fiscal.FiscalDeviceId), fiscal.FiscalDocumentNumber);
        await finish.ExecuteNonQueryAsync(token);
    }

    private static async Task<List<StockAllocation>> SelectMarkedReturnLotsAsync(NpgsqlTransaction transaction, Guid original,
        Guid product, string[] codes, HashSet<string> returning, CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT movement.lot_id, -movement.quantity_milli FROM inventory_movement AS movement
            JOIN inventory_lot AS lot ON lot.id = movement.lot_id
            WHERE movement.document_id = $1 AND lot.product_id = $2
                AND NOT EXISTS (SELECT 1 FROM inventory_marking_receipt_lot WHERE lot_id = lot.id)
            ORDER BY lot.id;
            """, original, product);
        var allocations = new List<StockAllocation>();
        var offset = 0;
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var quantity = rows.GetInt64(1);
            var count = quantity / 1000;
            if (quantity <= 0 || quantity % 1000 != 0 || count > codes.Length - offset)
            {
                throw Failure(StatusCode.FailedPrecondition, "The original stock movements do not match the marked packages.");
            }

            var units = (int)count;
            var restored = 0;
            for (var index = offset; index < offset + units; index++)
            {
                if (returning.Contains(codes[index]))
                {
                    restored++;
                }
            }
            if (restored != 0)
            {
                allocations.Add(new StockAllocation(rows.GetInt64(0), restored * 1000L));
            }
            offset += units;
        }
        if (offset != codes.Length)
        {
            throw Failure(StatusCode.FailedPrecondition, "The original lots could not be matched to the marked packages.");
        }
        return allocations;
    }

    private static async Task RequireUnusedMarkingDocumentAsync(NpgsqlTransaction transaction, Guid device, long number,
        CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT 1 FROM inventory_marked_sale WHERE fiscal_device_id = $1 AND fiscal_document_number = $2
            UNION ALL
            SELECT 1 FROM inventory_marked_return WHERE fiscal_device_id = $1 AND fiscal_document_number = $2;
            """, device, number);
        if (await query.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.AlreadyExists, "That fiscal document already belongs to a marked checkout.");
        }
    }

    private static string[] ReturnedIdentities(SubmitRegisterReturnRequest receipt) =>
        receipt.MarkingCodes.Select(mark => MarkingDataMatrix.Identity(mark.DataMatrix)).ToArray();
}
