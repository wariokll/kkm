using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeEgaisReturnsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 26;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            ALTER TABLE inventory_egais_mark_sale DROP CONSTRAINT inventory_egais_mark_sale_pkey,
                ADD PRIMARY KEY(code, sale_id), ADD COLUMN returned_by uuid REFERENCES inventory_document(id);
            CREATE UNIQUE INDEX inventory_egais_mark_active_sale ON inventory_egais_mark_sale(code) WHERE returned_by IS NULL;
            CREATE INDEX inventory_egais_mark_return ON inventory_egais_mark_sale(returned_by) WHERE returned_by IS NOT NULL;
            CREATE TABLE inventory_egais_return_cheque (
                receipt_id uuid PRIMARY KEY,
                original_receipt_id uuid NOT NULL REFERENCES inventory_register_sale(receipt_id),
                register_id uuid NOT NULL,
                cashier_id uuid NOT NULL,
                participant text NOT NULL,
                fiscal_register text NOT NULL,
                fiscal_shift integer NOT NULL,
                fiscal_document integer NOT NULL,
                request bytea NOT NULL,
                document bytea NOT NULL,
                started_at timestamptz NOT NULL DEFAULT statement_timestamp(),
                state text NOT NULL CHECK (state IN ('sending', 'signed', 'rejected', 'unknown')),
                result_code text NOT NULL DEFAULT '',
                verification_url text NOT NULL DEFAULT '',
                signature text NOT NULL DEFAULT '',
                stock_posted boolean NOT NULL DEFAULT false
            );
            CREATE UNIQUE INDEX inventory_egais_return_source ON inventory_egais_return_cheque(original_receipt_id)
                WHERE state <> 'rejected' AND NOT stock_posted;
            CREATE UNIQUE INDEX inventory_egais_return_fiscal ON inventory_egais_return_cheque(participant, fiscal_register, fiscal_shift, fiscal_document)
                WHERE state <> 'rejected';
            INSERT INTO inventory_schema VALUES (26);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<StoredEgaisReturn?> FindEgaisReturnChequeAsync(Guid actor, Guid receipt, Guid register, Guid epoch, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await RequireRegisterEpochAsync(transaction, epoch, token);
        return await ReadEgaisReturnChequeAsync(transaction, actor, receipt, register, token);
    }

    private static async Task<StoredEgaisReturn?> ReadEgaisReturnChequeAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt,
        Guid register, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT cashier_id, register_id, request, state, started_at < statement_timestamp() - interval '45 seconds',
                result_code, verification_url, signature, stock_posted
            FROM inventory_egais_return_cheque WHERE receipt_id = $1;
            """, receipt);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }
        if (row.GetGuid(0) != actor || row.GetGuid(1) != register)
        {
            throw Failure(StatusCode.PermissionDenied, "The EGAIS return belongs to another register or cashier.");
        }
        var state = ReadEgaisTransportState(row.GetString(3), row.GetBoolean(4));
        return new StoredEgaisReturn(row.GetFieldValue<byte[]>(2), new EgaisReturnCheque
        {
            ReceiptId = receipt.ToString(), Status = state, ResultCode = EgaisTransportCode(state, row.GetString(5)),
            VerificationUrl = row.GetString(6), Signature = row.GetString(7), StockPosted = row.GetBoolean(8)
        });
    }

    public async Task<string> FindEgaisReturnConnectionAsync(Guid original, Guid register, Guid epoch, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await RequireRegisterEpochAsync(transaction, epoch, token);
        await RequireOriginalRegisterAsync(transaction, original, register, token);
        var sale = await ReadOriginalEgaisSaleAsync(transaction, original, token)
            ?? throw Failure(StatusCode.FailedPrecondition, "The original receipt has no posted EGAIS sale.");
        await using var lookup = Command(transaction, "SELECT request FROM inventory_egais_sale_cheque WHERE reservation_id = $1 AND state = 'signed';",
            Guid.Parse(sale.EgaisConfirmation.ReservationId));
        return await lookup.ExecuteScalarAsync(token) is byte[] data
            ? SubmitEgaisSaleChequeRequest.Parser.ParseFrom(data).Connection
            : throw Failure(StatusCode.FailedPrecondition, "The original EGAIS signature is unavailable.");
    }

    public Task<PendingEgaisReturn> StartEgaisReturnChequeAsync(Guid actor, Guid receipt, Guid register, Guid original, Guid epoch,
        SubmitRegisterReturnRequest request, SaleLineData[] lines, EgaisSaleDestination destination, CancellationToken token) =>
        WriteAsync(async transaction =>
    {
        await RequireRegisterEpochAsync(transaction, epoch, token);
        if (await ReadEgaisReturnChequeAsync(transaction, actor, receipt, register, token) is { } replay)
        {
            replay.RequireSameRequest(request);
            return new PendingEgaisReturn(replay.Cheque, null);
        }
        await using var used = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1)
                OR EXISTS (SELECT 1 FROM prototype_events WHERE event_id = $1);
            """, receipt);
        if (await used.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.AlreadyExists, "The return ID already belongs to a posted operation.");
        }
        await RequireOriginalRegisterAsync(transaction, original, register, token);
        await CheckReturnSourceAsync(transaction, original, "customer_return", token);
        await RequireNoPendingEgaisReturnAsync(transaction, original, receipt, token);
        var bytes = request.ToByteArray();
        await RequireReturnApprovalAsync(transaction, actor, receipt, register, original, epoch, lines, bytes, token);
        await CheckEgaisReturnAsync(transaction, original, request, lines, token);
        await CheckRegisterCardRefundAsync(transaction, receipt, original, lines, request, token);
        var proof = request.EgaisConfirmation;
        var sale = await ReadOriginalEgaisSaleAsync(transaction, original, token);
        var source = sale!.EgaisConfirmation;
        if (source.FiscalRegisterNumber != proof.FiscalRegisterNumber
            || proof.FiscalDocumentNumber <= source.FiscalDocumentNumber || proof.FiscalShiftNumber < source.FiscalShiftNumber)
        {
            throw Failure(StatusCode.FailedPrecondition, "The return requires a later fiscal document on the original device.");
        }
        await RequireUnusedEgaisFiscalSlotAsync(transaction, destination.Participant, proof.FiscalRegisterNumber,
            proof.FiscalShiftNumber, proof.FiscalDocumentNumber, token);
        await using var read = Command(transaction, """
            SELECT document FROM inventory_egais_sale_cheque WHERE reservation_id = $1 AND participant = $2 AND state = 'signed';
            """, Guid.Parse(source.ReservationId), destination.Participant);
        var xml = await read.ExecuteScalarAsync(token) as byte[]
            ?? throw Failure(StatusCode.FailedPrecondition, "The original cheque belongs to a different EGAIS participant.");
        var document = CreateEgaisReturnXml(xml, receipt, proof, destination.LocalTime);
        await using var save = Command(transaction, """
            INSERT INTO inventory_egais_return_cheque(receipt_id, original_receipt_id, register_id, cashier_id, participant,
                fiscal_register, fiscal_shift, fiscal_document, request, document, state)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, 'sending');
            """, receipt, original, register, actor, destination.Participant,
            proof.FiscalRegisterNumber, proof.FiscalShiftNumber, proof.FiscalDocumentNumber, bytes, document);
        await save.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, actor, "inventory.egais_return_started", receipt, token);
        return new PendingEgaisReturn(new EgaisReturnCheque { ReceiptId = request.ReceiptId, Status = EgaisSaleChequeStatus.Sending }, document);
    }, token);

    public Task<EgaisReturnCheque> FinishEgaisReturnChequeAsync(Guid actor, Guid receipt, Guid register, EgaisSaleTransportReply result) =>
        WriteAsync(async transaction =>
        {
            await CompleteEgaisReturnChequeAsync(transaction, actor, receipt, result, reviewed: false, CancellationToken.None);
            return (await ReadEgaisReturnChequeAsync(transaction, actor, receipt, register, CancellationToken.None))!.Cheque;
        }, CancellationToken.None);

    private async Task CompleteEgaisReturnChequeAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt,
        EgaisSaleTransportReply result, bool reviewed, CancellationToken token)
    {
        var state = EgaisTransportState(result.Status);
        await using var complete = Command(transaction, """
            UPDATE inventory_egais_return_cheque SET state = $2, result_code = $3, verification_url = $4, signature = $5
            WHERE receipt_id = $1 AND (state = 'sending' OR ($6 AND state = 'unknown'));
            """, receipt, state, result.ResultCode, result.VerificationUrl, result.Signature, reviewed);
        if (await complete.ExecuteNonQueryAsync(token) == 1)
        {
            await audit.AppendAsync(transaction, actor, "inventory.egais_return_" + state, receipt, token);
        }
    }

    private static async Task RequireNoPendingEgaisReturnAsync(NpgsqlTransaction transaction, Guid original, Guid except, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT 1 FROM inventory_egais_return_cheque WHERE original_receipt_id = $1 AND receipt_id <> $2
                AND state <> 'rejected' AND NOT stock_posted;
            """, original, except);
        if (await lookup.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "The original receipt already has an unfinished EGAIS return.");
        }
    }

    private static async Task RequireUnusedEgaisFiscalSlotAsync(NpgsqlTransaction transaction, string participant, string device, int shift,
        int document, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT 1 FROM inventory_egais_sale_cheque
            WHERE participant = $1 AND fiscal_register = $2 AND fiscal_shift = $3 AND fiscal_document = $4 AND state NOT IN ('rejected', 'cancelled')
            UNION ALL
            SELECT 1 FROM inventory_egais_return_cheque
            WHERE participant = $1 AND fiscal_register = $2 AND fiscal_shift = $3 AND fiscal_document = $4 AND state <> 'rejected';
            """, participant, device, shift, document);
        if (await lookup.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.AlreadyExists, "This fiscal document number already has an EGAIS cheque.");
        }
    }

    private static byte[] CreateEgaisReturnXml(byte[] original, Guid receipt, RegisterEgaisReturnConfirmation proof, DateTime localTime)
    {
        XNamespace envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
        XNamespace cheque = "http://fsrar.ru/WEGAIS/ChequeV3";
        var root = XElement.Parse(Encoding.UTF8.GetString(original));
        var document = root.Element(envelope + "Document")!.Element(envelope + "ChequeV3")!;
        var header = document.Element(cheque + "Header")!;
        document.SetElementValue(cheque + "Identity", receipt);
        header.SetElementValue(cheque + "Number", proof.FiscalDocumentNumber);
        header.SetElementValue(cheque + "Shift", proof.FiscalShiftNumber);
        header.SetElementValue(cheque + "Date", localTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
        header.SetElementValue(cheque + "Type", "Возврат");
        var marks = proof.Marks.Select(mark => mark.Code).ToHashSet(StringComparer.Ordinal);
        var content = document.Element(cheque + "Content")!;
        var bottles = content.Elements(cheque + "Bottle").Where(bottle => marks.Contains((string?)bottle.Element(cheque + "Barcode") ?? "")).ToArray();
        if (bottles.Length != marks.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "The original EGAIS cheque does not contain all returned bottles.");
        }
        content.ReplaceNodes(bottles);
        return Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
    }

    internal sealed record StoredEgaisReturn(byte[] Request, EgaisReturnCheque Cheque)
    {
        public void RequireSameRequest(SubmitRegisterReturnRequest request)
        {
            if (!Request.AsSpan().SequenceEqual(request.ToByteArray()))
            {
                throw Failure(StatusCode.AlreadyExists, "This EGAIS return already has different details.");
            }
        }
    }

    internal sealed record PendingEgaisReturn(EgaisReturnCheque Cheque, byte[]? Document);
}
