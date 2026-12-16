using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeCardPaymentsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 17;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var schema = Command(transaction, """
            CREATE TABLE inventory_register_card_payment (
                receipt_id uuid PRIMARY KEY REFERENCES inventory_document(id),
                operation_id uuid NOT NULL UNIQUE,
                amount_kopecks bigint NOT NULL CHECK (amount_kopecks > 0)
            );
            INSERT INTO inventory_schema VALUES (17);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    private static async Task WriteRegisterCardPaymentAsync(NpgsqlTransaction transaction, Guid receipt,
        RegisterSalePricing? pricing, RegisterBonusCard? bonus, RegisterCardPayment card, CancellationToken token)
    {
        var operation = RequiredId(card.OperationId, "card_payment.operation_id");
        if (pricing is null || card.AmountKopecks <= 0 || bonus is { PaymentKopecks: > 0 }
            || pricing.Lines.Sum(line => line.TotalKopecks) != card.AmountKopecks)
        {
            throw Invalid("The card payment must cover the priced receipt.");
        }

        await using var write = Command(transaction, """
            INSERT INTO inventory_register_card_payment(receipt_id, operation_id, amount_kopecks)
            VALUES ($1, $2, $3) ON CONFLICT(operation_id) DO NOTHING;
            """, receipt, operation, card.AmountKopecks);
        if (await write.ExecuteNonQueryAsync(token) != 1)
        {
            throw Failure(StatusCode.AlreadyExists, "This terminal operation is already linked to a different receipt.");
        }
    }
}
