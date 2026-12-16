using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeBonusPaymentsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 16;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_bonus_entry ADD COLUMN earned_kopecks bigint NOT NULL DEFAULT 0,
                ADD COLUMN paid_kopecks bigint NOT NULL DEFAULT 0;
            UPDATE inventory_bonus_entry SET earned_kopecks = delta_kopecks WHERE document_id = sale_id;
            CREATE TABLE inventory_bonus_payment (
                id uuid PRIMARY KEY,
                receipt_id uuid NOT NULL,
                register_id uuid NOT NULL,
                cashier_id uuid NOT NULL REFERENCES access_user(id),
                customer_id uuid REFERENCES inventory_counterparty(id),
                amount_kopecks bigint NOT NULL CHECK (amount_kopecks >= 0),
                request bytea NOT NULL,
                state text NOT NULL CHECK (state IN ('reserved', 'released', 'consumed'))
            );
            CREATE UNIQUE INDEX inventory_bonus_payment_receipt ON inventory_bonus_payment (receipt_id)
                WHERE state <> 'released';
            CREATE INDEX inventory_bonus_payment_customer ON inventory_bonus_payment (customer_id)
                WHERE state = 'reserved';
            INSERT INTO inventory_schema VALUES (16);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<BonusPaymentReservation> ReserveBonusPaymentAsync(Guid actor, Guid receipt, Guid register,
        SubmitRegisterSaleRequest request, SaleLineData[] lines, CancellationToken token) =>
        WriteAsync(transaction => ReserveBonusPaymentInTransactionAsync(transaction, actor, receipt, register, request, lines,
            egais: false, token), token);

    private async Task<BonusPaymentReservation> ReserveBonusPaymentInTransactionAsync(NpgsqlTransaction transaction, Guid actor,
        Guid receipt, Guid register, SubmitRegisterSaleRequest request, SaleLineData[] lines, bool egais, CancellationToken token)
    {
        if (request.Pricing is not { } pricing || request.BonusCard is not { PaymentKopecks: > 0 } card)
        {
            throw Invalid("A positive bonus payment and priced lines are required.");
        }

        var id = RequiredId(card.ReservationId, "bonus_card.reservation_id");
        var customer = RequiredId(request.CustomerId, "customer_id");
        var epoch = StockService.RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        await RequireRegisterEpochAsync(transaction, epoch, token);
        var body = request.ToByteArray();
        await using var existing = Command(transaction, """
            SELECT receipt_id, register_id, cashier_id, request, state FROM inventory_bonus_payment WHERE id = $1;
            """, id);
        await using (var row = await existing.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token))
            {
                if (row.GetGuid(0) != receipt || row.GetGuid(1) != register || row.GetGuid(2) != actor)
                {
                    throw Failure(StatusCode.PermissionDenied, "The bonus reservation belongs to another operation.");
                }
                if (row.GetString(4) == "released")
                {
                    throw Failure(StatusCode.FailedPrecondition, "The bonus reservation has been released.");
                }
                if (!row.GetFieldValue<byte[]>(3).AsSpan().SequenceEqual(body))
                {
                    throw Failure(StatusCode.AlreadyExists, "The reservation has different receipt details.");
                }
                return new BonusPaymentReservation { Id = id.ToString() };
            }
        }

        await using var posted = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1)
                OR EXISTS (SELECT 1 FROM prototype_events WHERE event_id = $1)
                OR EXISTS (SELECT 1 FROM inventory_bonus_payment WHERE receipt_id = $1 AND state <> 'released');
            """, receipt);
        if (await posted.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.AlreadyExists, "The receipt has already been posted or reserved.");
        }

        if (!egais)
        {
            await RequireSaleWithoutEgaisMarksAsync(transaction, lines, token);
            await RequireSaleWithoutPiotMarksAsync(transaction, lines, token);
            await CheckRegisterSalePricingAsync(transaction, pricing, lines, token);
        }
        await ReadBonusProgramRateAsync(transaction, customer, card, token);
        if (card.PaymentKopecks > pricing.Lines.Sum(line => line.TotalKopecks))
        {
            throw Invalid("The bonus payment exceeds the receipt total.");
        }

        await using var available = Command(transaction, """
            SELECT COALESCE((SELECT sum(delta_kopecks) FROM inventory_bonus_entry WHERE customer_id = $1), 0)
                - COALESCE((SELECT sum(amount_kopecks) FROM inventory_bonus_payment WHERE customer_id = $1 AND state = 'reserved'), 0)
                >= $2;
            """, customer, card.PaymentKopecks);
        if (await available.ExecuteScalarAsync(token) is not true)
        {
            throw Failure(egais ? StatusCode.ResourceExhausted : StatusCode.FailedPrecondition, "The available bonus balance is insufficient.");
        }

        await using var insert = Command(transaction, """
            INSERT INTO inventory_bonus_payment(id, receipt_id, register_id, cashier_id, customer_id, amount_kopecks, request, state)
            VALUES ($1, $2, $3, $4, $5, $6, $7, 'reserved');
            """, id, receipt, register, actor, customer, card.PaymentKopecks, body);
        await insert.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, actor, "loyalty.payment_reserved", receipt, token);
        return new BonusPaymentReservation { Id = id.ToString() };
    }

    public Task<BonusPaymentReservation> ReleaseBonusPaymentAsync(Guid actor, Guid id, Guid receipt, Guid register,
        Guid epoch, CancellationToken token) => WriteAsync(async transaction =>
    {
        await RequireRegisterEpochAsync(transaction, epoch, token);
        await using var release = Command(transaction, """
            UPDATE inventory_bonus_payment SET state = 'released'
            WHERE id = $1 AND receipt_id = $2 AND register_id = $3 AND cashier_id = $4 AND state = 'reserved'
                AND NOT EXISTS (SELECT 1 FROM inventory_egais_sale_cheque
                    WHERE bonus_reservation_id = $1 AND state IN ('sending', 'signed', 'unknown'));
            """, id, receipt, register, actor);
        if (await release.ExecuteNonQueryAsync(token) != 0)
        {
            await audit.AppendAsync(transaction, actor, "loyalty.payment_released", receipt, token);
            return new BonusPaymentReservation { Id = id.ToString() };
        }

        // A release may arrive before the first reservation request after a connection loss.
        await using var tombstone = Command(transaction, """
            INSERT INTO inventory_bonus_payment(id, receipt_id, register_id, cashier_id, amount_kopecks, request, state)
            VALUES ($1, $2, $3, $4, 0, ''::bytea, 'released') ON CONFLICT(id) DO NOTHING;
            """, id, receipt, register, actor);
        await tombstone.ExecuteNonQueryAsync(token);
        await using var lookup = Command(transaction, """
            SELECT state FROM inventory_bonus_payment WHERE id = $1 AND receipt_id = $2 AND register_id = $3 AND cashier_id = $4;
            """, id, receipt, register, actor);
        return await lookup.ExecuteScalarAsync(token) switch
        {
            "released" => new BonusPaymentReservation { Id = id.ToString() },
            "reserved" => throw Failure(StatusCode.FailedPrecondition, "Cancel the EGAIS cheque before releasing its bonus payment."),
            "consumed" => throw Failure(StatusCode.FailedPrecondition, "A posted bonus payment cannot be released."),
            _ => throw Failure(StatusCode.PermissionDenied, "The bonus reservation belongs to another operation.")
        };
    }, token);

    private static async Task ConsumeBonusPaymentAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid register,
        RegisterBonusCard? card, byte[] request, CancellationToken token)
    {
        if (card is { PaymentKopecks: < 0 } || card is { PaymentKopecks: 0, ReservationId.Length: > 0 })
        {
            throw Invalid("A bonus reservation requires a positive bonus payment.");
        }

        if (card is not { PaymentKopecks: > 0 })
        {
            await using var pending = Command(transaction, """
                SELECT 1 FROM inventory_bonus_payment WHERE receipt_id = $1 AND state = 'reserved';
                """, receipt);
            if (await pending.ExecuteScalarAsync(token) is not null)
            {
                throw Failure(StatusCode.FailedPrecondition, "The receipt has a different bonus reservation.");
            }
            return;
        }

        await using var consume = Command(transaction, """
            UPDATE inventory_bonus_payment SET state = 'consumed'
            WHERE id = $1 AND receipt_id = $2 AND register_id = $3 AND cashier_id = $4 AND request = $5 AND state = 'reserved';
            """, RequiredId(card.ReservationId, "bonus_card.reservation_id"), receipt, register, actor, request);
        if (await consume.ExecuteNonQueryAsync(token) != 1)
        {
            throw Failure(StatusCode.FailedPrecondition, "The bonus reservation does not match the receipt.");
        }
    }
}
