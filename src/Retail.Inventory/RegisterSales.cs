using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeRegisterSalesAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 11;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_register_sale (
                receipt_id uuid PRIMARY KEY REFERENCES prototype_events (event_id),
                register_id uuid NOT NULL,
                cashier_id uuid NOT NULL,
                FOREIGN KEY (receipt_id) REFERENCES inventory_document (id)
            );
            INSERT INTO inventory_schema VALUES (11);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static async Task InitializeRegisterReturnsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 12;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_register_return (
                receipt_id uuid PRIMARY KEY REFERENCES prototype_events (event_id),
                original_receipt_id uuid NOT NULL REFERENCES inventory_register_sale(receipt_id),
                register_id uuid NOT NULL,
                cashier_id uuid NOT NULL,
                FOREIGN KEY (receipt_id) REFERENCES inventory_document (id)
            );
            INSERT INTO inventory_schema VALUES (12);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<SubmitRegisterSaleReply> SubmitRegisterSaleAsync(Guid actor, Guid id, Guid register, Guid warehouse,
        Guid? customer, Guid? epoch, SaleLineData[] lines, RegisterSalePricing? pricing, RegisterBonusCard? bonusCard,
        RegisterCardPayment? card, EgaisSaleConfirmation? egais, RegisterMarkedFiscalConfirmation? marking,
        RegisterAgeEvidence? age, byte[] request, CancellationToken token) =>
        SubmitRegisterEventAsync(actor, id, register, null, epoch, request,
            async transaction =>
            {
                if (pricing is not null && marking is null)
                {
                    await CheckRegisterSalePricingAsync(transaction, pricing, lines, token);
                }
                await ConsumeBonusPaymentAsync(transaction, actor, id, register, bonusCard, request, token);

                return await PostInTransactionAsync(transaction, actor, id, "sale", request, null, customer,
                    async sale =>
                    {
                        if (marking is not null)
                        {
                            await ApplyMarkedSaleAsync(sale, actor, id, register, marking, request, token);
                        }
                        else if (egais is null)
                        {
                            await ApplySaleAsync(sale, id, warehouse, lines, token);
                        }
                        else
                        {
                            await ApplyEgaisSaleAsync(sale, actor, id, register, warehouse, lines, pricing!, egais, token);
                        }
                        if (age is not null)
                        {
                            await audit.AppendAsync(sale, actor, "register.sale.age_verified", id, token);
                        }
                        if (card is not null)
                        {
                            await WriteRegisterCardPaymentAsync(sale, id, pricing, bonusCard, card, token);
                        }
                        if (bonusCard is not null)
                        {
                            await EarnBonusAsync(sale, actor, id, customer!.Value, pricing!, bonusCard, token);
                        }
                    }, token, markedSale: marking is not null);
            }, token);

    public Task<SubmitRegisterSaleReply> SubmitRegisterReturnAsync(Guid actor, Guid id, Guid register, Guid original,
        Guid? epoch, SaleLineData[] lines, byte[] request, CancellationToken token) =>
        SubmitRegisterEventAsync(actor, id, register, original, epoch, request,
            async transaction =>
            {
                var manager = await RequireReturnApprovalAsync(transaction, actor, id, register, original, epoch, lines, request, token);
                var returnReceipt = SubmitRegisterReturnRequest.Parser.ParseFrom(request);
                if (returnReceipt.MarkingCodes.Count == 0)
                {
                    await RequireUnmarkedReturnAsync(transaction, original, token);
                }
                await RequireNoPendingEgaisReturnAsync(transaction, original, id, token);
                if (returnReceipt.EgaisConfirmation is not null)
                {
                    var signed = await ReadEgaisReturnChequeAsync(transaction, actor, id, register, token);
                    var approvedRequest = returnReceipt.Clone();
                    approvedRequest.EgaisTerminalOperationId = "";
                    if (signed?.Cheque.Status != EgaisSaleChequeStatus.Signed || !signed.Request.AsSpan().SequenceEqual(approvedRequest.ToByteArray()))
                    {
                        throw Failure(StatusCode.FailedPrecondition, "The fiscal return must match its signed EGAIS cheque.");
                    }
                }
                else if (await ReadOriginalEgaisSaleAsync(transaction, original, token) is { } egaisSale)
                {
                    await CheckEgaisReturnAmountsAsync(transaction, original, egaisSale, returnReceipt, lines, token);
                }
                await CheckRegisterCardRefundAsync(transaction, id, original, lines, returnReceipt, token);
                await CheckRegisterCashReturnAsync(transaction, id, original, returnReceipt, lines, token);
                var document = await PostInTransactionAsync(transaction, actor, id, "customer_return", request, null, null,
                    async posted =>
                    {
                        if (returnReceipt.MarkingFiscal is not null)
                        {
                            await ApplyMarkedReturnAsync(posted, id, original, returnReceipt, lines, token);
                        }
                        else if (returnReceipt.EgaisConfirmation is null)
                        {
                            await ApplyReturnAsync(posted, id, original, true, lines, token);
                        }
                        else
                        {
                            await ApplyEgaisReturnAsync(posted, id, original, returnReceipt, lines, token);
                        }
                        if (returnReceipt.CardRefund is { } refund)
                        {
                            var operation = returnReceipt.EgaisTerminalOperationId.Length == 0 ? id
                                : Guid.Parse(returnReceipt.EgaisTerminalOperationId);
                            await WriteRegisterCardRefundAsync(posted, id, operation, original, refund.AmountKopecks, token);
                        }
                        await using var keepEvidence = Command(posted, """
                            UPDATE inventory_register_cash_return_part SET posted = true WHERE receipt_id = $1 AND NOT posted;
                            """, id);
                        await keepEvidence.ExecuteNonQueryAsync(token);
                        await AdjustSaleBonusAsync(posted, actor, id, original, reverseSale: false, token);
                    }, token, returnOf: original, markedReturn: returnReceipt.MarkingFiscal is not null);
                await audit.AppendAsync(transaction, manager, "register.return.approval_used", id, token);
                return document;
            }, token);

    private Task<SubmitRegisterSaleReply> SubmitRegisterEventAsync(Guid actor, Guid id, Guid register, Guid? original,
        Guid? epoch, byte[] request, Func<NpgsqlTransaction, Task<DocumentReply>> post, CancellationToken token) =>
        WriteAsync(async transaction =>
    {
        if (epoch is { } expected)
        {
            await RequireRegisterEpochAsync(transaction, expected, token);
        }

        var type = original.HasValue ? PostgresEventStore.RegisterReturnType : PostgresEventStore.RegisterSaleType;
        var reservation = await PostgresEventStore.ReserveAsync(transaction, id, type, request, token);
        if (reservation is null)
        {
            throw Failure(StatusCode.AlreadyExists, "The receipt ID already belongs to a different event.");
        }

        if (reservation.Duplicate)
        {
            await using var lookup = Command(transaction, original.HasValue
                ? "SELECT cashier_id FROM inventory_register_return WHERE receipt_id = $1;"
                : "SELECT cashier_id FROM inventory_register_sale WHERE receipt_id = $1;", id);
            if (await lookup.ExecuteScalarAsync(token) is not Guid cashier)
            {
                throw Failure(StatusCode.AlreadyExists, "The receipt ID belongs to an event without a register document.");
            }

            if (cashier != actor)
            {
                throw Failure(StatusCode.PermissionDenied, "The receipt belongs to a different operator.");
            }
        }
        else
        {
            if (original is { } source)
            {
                await RequireOriginalRegisterAsync(transaction, source, register, token);
            }

            var document = await post(transaction);
            if (document.Duplicate)
            {
                throw Failure(StatusCode.AlreadyExists, "The receipt ID already belongs to an unlinked stock document.");
            }

            await using var link = original is { } returned
                ? Command(transaction, """
                    INSERT INTO inventory_register_return (receipt_id, register_id, cashier_id, original_receipt_id, cash_parts_recorded)
                    VALUES ($1, $2, $3, $4, EXISTS (
                        SELECT 1 FROM inventory_register_cash_return_part WHERE receipt_id = $1 AND posted));
                    """, id, register, actor, returned)
                : Command(transaction, """
                    INSERT INTO inventory_register_sale (receipt_id, register_id, cashier_id) VALUES ($1, $2, $3);
                    """, id, register, actor);
            await link.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, actor, "event.appended", id, token);
        }

        var reply = new SubmitRegisterSaleReply
        {
            DocumentId = id.ToString(), JournalSequence = reservation.Sequence, Duplicate = reservation.Duplicate
        };
        await using var bonus = Command(transaction, "SELECT delta_kopecks FROM inventory_bonus_entry WHERE document_id = $1;", id);
        if (await bonus.ExecuteScalarAsync(token) is long delta)
        {
            reply.BonusDeltaKopecks = delta;
        }
        return reply;
    }, token);

    private static async Task RequireRegisterEpochAsync(NpgsqlTransaction transaction, Guid expected, CancellationToken token)
    {
        await using var database = Command(transaction, "SELECT epoch FROM inventory_stock_epoch;");
        if (!expected.Equals(await database.ExecuteScalarAsync(token)))
        {
            throw Failure(StatusCode.FailedPrecondition, "The receipt belongs to a different server database.");
        }
    }

    private static async Task RequireOriginalRegisterAsync(NpgsqlTransaction transaction, Guid original, Guid register, CancellationToken token)
    {
        await using var source = Command(transaction,
            "SELECT register_id FROM inventory_register_sale WHERE receipt_id = $1;", original);
        if (await source.ExecuteScalarAsync(token) is not Guid registerId)
        {
            throw Failure(StatusCode.NotFound, "The original register receipt has not been posted.");
        }

        if (registerId != register)
        {
            throw Failure(StatusCode.PermissionDenied, "The original receipt belongs to a different register.");
        }
    }
}
