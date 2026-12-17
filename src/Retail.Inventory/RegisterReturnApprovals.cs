using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeRegisterReturnApprovalsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 13;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_register_return_approval (
                id uuid PRIMARY KEY,
                receipt_id uuid NOT NULL UNIQUE,
                cashier_id uuid NOT NULL REFERENCES access_user(id),
                manager_id uuid NOT NULL REFERENCES access_user(id),
                manager_login text NOT NULL,
                request bytea NOT NULL,
                CHECK (cashier_id <> manager_id)
            );
            INSERT INTO inventory_schema VALUES (13);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<RegisterReturnApproval> ApproveRegisterReturnAsync(Guid manager, Guid cashier, Guid id, Guid register,
        Guid original, Guid epoch, SaleLineData[] lines, long total, long vat, long? discount, long? bonusPayment,
        RegisterCardRefund? cardRefund, RegisterEgaisReturnConfirmation? egais, IReadOnlyCollection<RegisterMarkingCode> marking,
        CancellationToken token) =>
        WriteAsync(async transaction =>
    {
        if (manager == cashier)
        {
            throw Failure(StatusCode.PermissionDenied, "Another employee must approve the return.");
        }

        await RequireRegisterEpochAsync(transaction, epoch, token);
        var receipt = CanonicalReturn(id, register, original, epoch, lines, total, vat, discount, bonusPayment, cardRefund, egais, marking);
        var payload = receipt.ToByteArray();
        await using var roles = Command(transaction, """
            SELECT u.login FROM access_user u
            WHERE u.id = $1 AND EXISTS (SELECT 1 FROM access_user_role WHERE user_id = u.id AND role = 'manager')
                AND EXISTS (SELECT 1 FROM access_user_role WHERE user_id = $2 AND role IN ('cashier', 'admin'));
            """, manager, cashier);
        if (await roles.ExecuteScalarAsync(token) is not string login)
        {
            throw Failure(StatusCode.PermissionDenied, "An active manager and cashier are required.");
        }

        await using var lookup = Command(transaction, """
            SELECT id, manager_id, manager_login, cashier_id, request
            FROM inventory_register_return_approval WHERE receipt_id = $1;
            """, id);
        RegisterReturnApproval? existing = null;
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token))
            {
                if (row.GetGuid(1) != manager || row.GetGuid(3) != cashier
                    || !row.GetFieldValue<byte[]>(4).AsSpan().SequenceEqual(payload))
                {
                    throw Failure(StatusCode.AlreadyExists, "The receipt already has a different approval.");
                }

                existing = ReturnApproval(row.GetGuid(0), manager, row.GetString(2), cashier, receipt);
            }
        }

        await using var posted = Command(transaction, "SELECT 1 FROM inventory_register_return WHERE receipt_id = $1;", id);
        if (await posted.ExecuteScalarAsync(token) is not null)
        {
            return existing ?? throw Failure(StatusCode.AlreadyExists, "The return has already been posted. Refresh the register queue.");
        }

        if (existing is not null)
        {
            // A pre-upgrade approval may not have had its cash amounts checked.
            await CheckRegisterCashReturnAsync(transaction, id, original, receipt, lines, token);
            return existing;
        }

        try
        {
            await RequireOriginalRegisterAsync(transaction, original, register, token);
            await CheckReturnSourceAsync(transaction, original, "customer_return", token);
            if (marking.Count > 0)
            {
                if (await FindPendingMarkedReturnApprovalAsync(transaction, manager, cashier, original, receipt, token) is { } pending)
                {
                    return pending;
                }
                await ReserveMarkedReturnAsync(transaction, id, original, receipt, lines, token);
            }
            else if (egais is null)
            {
                await RequireUnmarkedReturnAsync(transaction, original, token);
                await RequireUnmarkedReversalAsync(transaction, original, token, lines);
                if (await ReadOriginalEgaisSaleAsync(transaction, original, token) is { } egaisSale)
                {
                    await CheckEgaisReturnAmountsAsync(transaction, original, egaisSale, receipt, lines, token);
                }
            }
            else
            {
                await RequireUnmarkedReturnAsync(transaction, original, token);
                await CheckEgaisReturnAsync(transaction, original, receipt, lines, token);
            }
            foreach (var line in lines)
            {
                var lots = await ReadReturnLotsAsync(transaction, original, line.Product, customerReturn: true, token);
                if (lots.Count == 0 || lots.Sum(lot => lot.Available) < line.Quantity)
                {
                    throw Failure(StatusCode.FailedPrecondition, "The approved quantity exceeds the remaining returnable stock.");
                }

                if (line.Quantity % QuantityStep(lots[0].QuantityDecimals) != 0)
                {
                    throw Failure(StatusCode.InvalidArgument, "The approved quantity does not match the measurement unit.");
                }
            }
            await CheckRegisterCardRefundAsync(transaction, id, original, lines, receipt, token);

            var approvalId = Guid.CreateVersion7();
            await using var save = Command(transaction, """
                INSERT INTO inventory_register_return_approval(id, receipt_id, cashier_id, manager_id, manager_login, request)
                VALUES ($1, $2, $3, $4, $5, $6);
                """, approvalId, id, cashier, manager, login, payload);
            await save.ExecuteNonQueryAsync(token);
            await CheckRegisterCashReturnAsync(transaction, id, original, receipt, lines, token);
            await audit.AppendAsync(transaction, manager, "register.return_approved", id, token);
            return ReturnApproval(approvalId, manager, login, cashier, receipt);
        }
        catch (RpcException rejection) when (cardRefund is null && egais is null && marking.Count == 0
            && rejection.StatusCode is StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.FailedPrecondition)
        {
            // We held the write gate, found no earlier approval, and this transaction rolls back.
            // Unlike a timeout this is an explicit refusal, not an unknown fiscal outcome.
            throw new RpcException(rejection.Status, new Metadata { { "retail-cash-approval", "not-issued" } });
        }
    }, token);

    private static async Task<Guid> RequireReturnApprovalAsync(NpgsqlTransaction transaction, Guid cashier, Guid id, Guid register,
        Guid original, Guid? epoch, SaleLineData[] lines, byte[] request, CancellationToken token)
    {
        var receipt = SubmitRegisterReturnRequest.Parser.ParseFrom(request);
        if (!Guid.TryParseExact(receipt.ApprovalId, "D", out var approval) || epoch is not { } database
            || !receipt.HasTotalKopecks || !receipt.HasVatKopecks)
        {
            throw Failure(StatusCode.PermissionDenied, "A manager must approve the return.");
        }

        var expected = CanonicalReturn(id, register, original, database, lines, receipt.TotalKopecks, receipt.VatKopecks,
            receipt.HasDiscountKopecks ? receipt.DiscountKopecks : null, receipt.HasBonusPaymentKopecks ? receipt.BonusPaymentKopecks : null,
            receipt.CardRefund, receipt.EgaisConfirmation, receipt.MarkingCodes);
        await using var lookup = Command(transaction, """
            SELECT manager_id FROM inventory_register_return_approval
            WHERE id = $1 AND cashier_id = $2 AND receipt_id = $3 AND request = $4;
            """, approval, cashier, id, expected.ToByteArray());
        return await lookup.ExecuteScalarAsync(token) is Guid manager ? manager
            : throw Failure(StatusCode.PermissionDenied, "The manager approval does not match the return.");
    }

    private static SubmitRegisterReturnRequest CanonicalReturn(Guid id, Guid register, Guid original, Guid epoch,
        SaleLineData[] lines, long total, long vat, long? discount, long? bonusPayment, RegisterCardRefund? cardRefund,
        RegisterEgaisReturnConfirmation? egais, IReadOnlyCollection<RegisterMarkingCode> marking)
    {
        var receipt = new SubmitRegisterReturnRequest
        {
            ReceiptId = id.ToString(), RegisterId = register.ToString(), OriginalReceiptId = original.ToString(),
            CacheEpoch = epoch.ToString(), TotalKopecks = total, VatKopecks = vat
        };
        receipt.CardRefund = cardRefund;
        receipt.MarkingCodes.AddRange(marking.OrderBy(mark => mark.DataMatrix, StringComparer.Ordinal));
        if (egais is not null)
        {
            receipt.EgaisConfirmation = egais.Clone();
            receipt.EgaisConfirmation.Marks.Clear();
            receipt.EgaisConfirmation.Marks.AddRange(egais.Marks.OrderBy(mark => mark.Code, StringComparer.Ordinal));
        }
        if (discount is { } amount)
        {
            receipt.DiscountKopecks = amount;
        }
        if (bonusPayment is { } returned)
        {
            receipt.BonusPaymentKopecks = returned;
        }

        receipt.Lines.AddRange(lines.OrderBy(line => line.Product).Select(line => new SaleLine
        {
            ProductId = line.Product.ToString(), QuantityMilli = line.Quantity
        }));
        return receipt;
    }

    private static RegisterReturnApproval ReturnApproval(Guid id, Guid manager, string login, Guid cashier,
        SubmitRegisterReturnRequest receipt) => new()
    {
        Id = id.ToString(), ManagerId = manager.ToString(), ManagerLogin = login, CashierId = cashier.ToString(), Receipt = receipt
    };
}
