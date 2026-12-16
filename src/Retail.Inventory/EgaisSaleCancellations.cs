using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    internal const int FirstEgaisCancellationNumber = 2_000_000_000;

    private static async Task InitializeEgaisSaleCancellationsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 24;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, $"""
            ALTER TABLE inventory_egais_sale_cheque DROP CONSTRAINT inventory_egais_sale_cheque_state_check,
                ADD CHECK (state IN ('sending', 'signed', 'rejected', 'unknown', 'cancelled'));
            DROP INDEX inventory_egais_sale_cheque_fiscal_number;
            CREATE UNIQUE INDEX inventory_egais_sale_cheque_fiscal_number
                ON inventory_egais_sale_cheque(participant, fiscal_register, fiscal_shift, fiscal_document)
                WHERE state NOT IN ('rejected', 'cancelled');
            CREATE SEQUENCE inventory_egais_virtual_document AS integer START WITH {FirstEgaisCancellationNumber};
            CREATE TABLE inventory_egais_sale_cancellation (
                reservation_id uuid PRIMARY KEY REFERENCES inventory_egais_sale_cheque(reservation_id),
                id uuid NOT NULL UNIQUE,
                virtual_number integer NOT NULL UNIQUE,
                document bytea NOT NULL,
                started_at timestamptz NOT NULL DEFAULT statement_timestamp(),
                state text NOT NULL CHECK (state IN ('sending', 'signed', 'rejected', 'unknown')),
                result_code text NOT NULL DEFAULT '',
                verification_url text NOT NULL DEFAULT '',
                signature text NOT NULL DEFAULT ''
            );
            INSERT INTO inventory_schema VALUES (24);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public Task<PendingEgaisCancellation> StartEgaisSaleCancellationAsync(Guid actor, Guid receipt, Guid register, Guid reservation,
        Guid epoch, CancelEgaisSaleChequeRequest request, EgaisSaleDestination destination, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await RequireRegisterEpochAsync(transaction, epoch, token);
            var existing = await ReadEgaisChequeAsync(transaction, actor, receipt, register, reservation, token)
                ?? throw Failure(StatusCode.NotFound, "The EGAIS cheque does not exist.");
            existing.RequireSameFiscalSlot(request);
            if (existing.Cheque.CancellationStatus != EgaisSaleChequeStatus.Unspecified)
            {
                return new PendingEgaisCancellation(existing.Cheque, Guid.Empty, null);
            }
            if (existing.Cheque is not { Status: EgaisSaleChequeStatus.Signed, StockPosted: false })
            {
                throw Failure(StatusCode.FailedPrecondition, "Only a signed EGAIS cheque without a posted sale can be cancelled.");
            }
            byte[] original;
            await using (var read = Command(transaction, """
                SELECT document FROM inventory_egais_sale_cheque WHERE reservation_id = $1 AND participant = $2;
                """, reservation, destination.Participant))
            {
                original = await read.ExecuteScalarAsync(token) as byte[]
                    ?? throw Failure(StatusCode.FailedPrecondition, "The UTM connection no longer serves the original participant.");
            }
            await using var sequence = Command(transaction, "SELECT nextval('inventory_egais_virtual_document')::integer;");
            var number = (int)(await sequence.ExecuteScalarAsync(token))!;
            var id = Guid.CreateVersion7();
            var document = CreateEgaisCancellationXml(original, id, number, destination.LocalTime);
            await using var insert = Command(transaction, """
                INSERT INTO inventory_egais_sale_cancellation(reservation_id, id, virtual_number, document, state)
                VALUES ($1, $2, $3, $4, 'sending');
                """, reservation, id, number, document);
            await insert.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, actor, "inventory.egais_cancellation_started", receipt, token);
            existing.Cheque.CancellationStatus = EgaisSaleChequeStatus.Sending;
            existing.Cheque.CancellationDocumentNumber = number;
            return new PendingEgaisCancellation(existing.Cheque, id, document);
        }, token);

    public Task<EgaisSaleCheque> FinishEgaisSaleCancellationAsync(Guid actor, Guid receipt, Guid register, Guid reservation,
        EgaisSaleTransportReply result) =>
        WriteAsync(async transaction =>
        {
            await CompleteEgaisSaleCancellationAsync(transaction, actor, receipt, reservation, result, reviewed: false, CancellationToken.None);
            return (await ReadEgaisChequeAsync(transaction, actor, receipt, register, reservation, CancellationToken.None))!.Cheque;
        }, CancellationToken.None);

    private async Task CompleteEgaisSaleCancellationAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid reservation,
        EgaisSaleTransportReply result, bool reviewed, CancellationToken token)
    {
        var state = EgaisTransportState(result.Status);
        await using var finish = Command(transaction, """
            UPDATE inventory_egais_sale_cancellation SET state = $2, result_code = $3, verification_url = $4, signature = $5
            WHERE reservation_id = $1 AND (state = 'sending' OR ($6 AND state = 'unknown'));
            """, reservation, state, result.ResultCode, result.VerificationUrl, result.Signature, reviewed);
        if (await finish.ExecuteNonQueryAsync(token) == 1)
        {
            if (state == "signed")
            {
                await using var cancel = Command(transaction, """
                    UPDATE inventory_egais_sale_cheque SET state = 'cancelled', result_code = 'utm-cancelled' WHERE reservation_id = $1;
                    """, reservation);
                await cancel.ExecuteNonQueryAsync(token);
                await using var release = Command(transaction, """
                    UPDATE inventory_egais_sale_reservation SET expires_at = statement_timestamp() WHERE reservation_id = $1;
                    """, reservation);
                await release.ExecuteNonQueryAsync(token);
                await ReleaseEgaisBonusAsync(transaction, actor, receipt, reservation, token);
            }
            await audit.AppendAsync(transaction, actor, "inventory.egais_cancellation_" + state, receipt, token);
        }
    }

    private static byte[] CreateEgaisCancellationXml(byte[] original, Guid id, int number, DateTime localTime)
    {
        XNamespace envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
        XNamespace cheque = "http://fsrar.ru/WEGAIS/ChequeV3";
        var root = XElement.Parse(Encoding.UTF8.GetString(original));
        var document = root.Element(envelope + "Document")!.Element(envelope + "ChequeV3")!;
        var header = document.Element(cheque + "Header")!;
        document.SetElementValue(cheque + "Identity", id);
        header.SetElementValue(cheque + "Number", number);
        header.SetElementValue(cheque + "Date", localTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
        header.SetElementValue(cheque + "Type", "Возврат");
        return Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
    }

    internal sealed record PendingEgaisCancellation(EgaisSaleCheque Cheque, Guid CancellationId, byte[]? Document);
}
