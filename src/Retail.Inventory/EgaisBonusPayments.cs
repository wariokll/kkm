using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeEgaisBonusPaymentsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 25;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            ALTER TABLE inventory_product ADD COLUMN egais_alcohol boolean NOT NULL DEFAULT false;
            UPDATE inventory_product product SET egais_alcohol = true WHERE EXISTS (
                SELECT 1 FROM inventory_lot lot WHERE lot.product_id = product.id AND lot.egais_registration_id IS NOT NULL);
            ALTER TABLE inventory_egais_sale_cheque ADD COLUMN bonus_reservation_id uuid REFERENCES inventory_bonus_payment(id);
            CREATE UNIQUE INDEX inventory_egais_sale_cheque_bonus ON inventory_egais_sale_cheque(bonus_reservation_id)
                WHERE bonus_reservation_id IS NOT NULL;
            INSERT INTO inventory_schema VALUES (25);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    private async Task<string> ReserveEgaisBonusAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid register,
        Guid reservation, Guid epoch, SubmitEgaisSaleChequeRequest request, ReserveEgaisSaleRequest reserved, CancellationToken token)
    {
        if (request.BonusPayment is not { } sale)
        {
            if (request.Pricing.Lines.Any(line => line.BonusPaymentKopecks != 0))
            {
                throw Invalid("The cheque needs a bonus payment for the line allocations.");
            }
            return "";
        }
        if (RequiredId(sale.ReceiptId, "bonus_payment.receipt_id") != receipt || RequiredId(sale.RegisterId, "bonus_payment.register_id") != register
            || StockService.RegisterEpoch(sale.CacheEpoch) != epoch || sale.Pricing?.Equals(request.Pricing) != true
            || sale.CardPayment is not null || sale.BonusCard is not { PaymentKopecks: > 0 } bonus
            || sale.EgaisConfirmation is not { } proof || RequiredId(proof.ReservationId, "bonus_payment.egais_confirmation.reservation_id") != reservation
            || proof.FiscalRegisterNumber != request.FiscalRegisterNumber || proof.FiscalShiftNumber != request.FiscalShiftNumber
            || proof.FiscalDocumentNumber != request.FiscalDocumentNumber)
        {
            throw Invalid("The bonus payment must describe the same EGAIS checkout.");
        }

        var lines = StockService.RegisterSaleLines(sale);
        RequireSameEgaisReservation(reserved, RequiredId(sale.WarehouseId, "bonus_payment.warehouse_id"), lines,
            proof.Marks.Select(mark => (mark.Code, (Guid?)RequiredId(mark.ProductId, "bonus_payment.mark.product_id"))).ToArray());
        var priced = sale.Pricing.Lines;
        if (priced.Any(line => line.BonusPaymentKopecks < 0 || line.BonusPaymentKopecks > line.TotalKopecks)
            || priced.Sum(line => line.BonusPaymentKopecks) != bonus.PaymentKopecks)
        {
            throw Invalid("The line allocations must add up to the bonus payment.");
        }
        await using var alcohol = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_product WHERE id = ANY($1)
                AND (requires_egais_mark OR egais_alcohol OR alcohol_kind <> ''));
            """, priced.Where(line => line.BonusPaymentKopecks > 0).Select(line => Guid.Parse(line.ProductId)).ToArray());
        if (await alcohol.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.FailedPrecondition, "Bonus payments on this receipt must be applied to non-alcohol products.");
        }
        return (await ReserveBonusPaymentInTransactionAsync(transaction, actor, receipt, register, sale, lines, egais: true, token)).Id;
    }

    private async Task ReleaseEgaisBonusAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid reservation,
        CancellationToken token)
    {
        await using var release = Command(transaction, """
            UPDATE inventory_bonus_payment payment SET state = 'released' FROM inventory_egais_sale_cheque cheque
            WHERE cheque.reservation_id = $1 AND payment.id = cheque.bonus_reservation_id AND payment.state = 'reserved';
            """, reservation);
        if (await release.ExecuteNonQueryAsync(token) == 1)
        {
            await audit.AppendAsync(transaction, actor, "loyalty.payment_released", receipt, token);
        }
    }
}
