using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeMarkedSaleCancellationsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 31;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var schema = Command(transaction, """
            CREATE TABLE inventory_marked_sale_cancellation (
                receipt_id uuid PRIMARY KEY,
                cashier_id uuid NOT NULL,
                register_id uuid NOT NULL,
                request bytea NOT NULL
            );
            INSERT INTO inventory_schema VALUES (31);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public Task<CancelMarkedSaleReply> CancelMarkedSaleAsync(Guid actor, Guid receipt, Guid register, Guid epoch,
        CancelMarkedSaleRequest request, CancellationToken token) => WriteAsync(async transaction =>
    {
        await RequireRegisterEpochAsync(transaction, epoch, token);
        var body = request.ToByteArray();
        await using var find = Command(transaction, """
            SELECT cashier_id, register_id, request FROM inventory_marked_sale_cancellation WHERE receipt_id = $1;
            """, receipt);
        await using (var row = await find.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token))
            {
                if (row.GetGuid(0) != actor || row.GetGuid(1) != register)
                {
                    throw Failure(StatusCode.PermissionDenied, "The cancellation belongs to another register or cashier.");
                }
                if (!row.GetFieldValue<byte[]>(2).AsSpan().SequenceEqual(body))
                {
                    throw Failure(StatusCode.AlreadyExists, "The receipt has a different cancellation request.");
                }
                return new CancelMarkedSaleReply { ReceiptId = receipt.ToString() };
            }
        }

        var stored = await ReadMarkedSaleAsync(transaction, actor, receipt, register, token);
        await using var occupied = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1
                UNION ALL SELECT 1 FROM prototype_events WHERE event_id = $1
                UNION ALL SELECT 1 FROM inventory_egais_sale_reservation WHERE receipt_id = $1);
            """, receipt);
        if (await occupied.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.FailedPrecondition, "The receipt is already posted or reserved by a different checkout.");
        }
        if (stored is null && request.AuthorizationId.Length != 0)
        {
            throw Failure(StatusCode.NotFound, "The fiscal authorization does not exist.");
        }
        if (stored is not null)
        {
            var prepared = PrepareMarkedSaleRequest.Parser.ParseFrom(stored.Request);
            var authorized = PrepareMarkedSaleReply.Parser.ParseFrom(stored.Response);
            if (request.FiscalDeviceId != prepared.FiscalDeviceId || request.FiscalShiftId != prepared.FiscalShiftId
                || (request.AuthorizationId.Length != 0 && request.AuthorizationId != authorized.AuthorizationId))
            {
                throw Failure(StatusCode.FailedPrecondition, "The cancellation does not match the marking authorization.");
            }

            await using var codes = Command(transaction, "DELETE FROM inventory_marked_sale_code WHERE receipt_id = $1;", receipt);
            await codes.ExecuteNonQueryAsync(token);
            await using var lots = Command(transaction, "DELETE FROM inventory_marked_sale_lot WHERE receipt_id = $1;", receipt);
            await lots.ExecuteNonQueryAsync(token);
        }

        await using var insert = Command(transaction, """
            INSERT INTO inventory_marked_sale_cancellation(receipt_id, cashier_id, register_id, request) VALUES ($1, $2, $3, $4);
            """, receipt, actor, register, body);
        await insert.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, actor, "register.marked_sale_cancelled", receipt, token);
        return new CancelMarkedSaleReply { ReceiptId = receipt.ToString() };
    }, token);

    private static async Task RequireMarkedSaleNotCancelledAsync(NpgsqlTransaction transaction, Guid receipt, CancellationToken token)
    {
        await using var lookup = Command(transaction, "SELECT 1 FROM inventory_marked_sale_cancellation WHERE receipt_id = $1;", receipt);
        if (await lookup.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "The marked receipt was cancelled.");
        }
    }
}
