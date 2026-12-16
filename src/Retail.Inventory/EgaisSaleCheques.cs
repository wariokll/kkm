using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Pricing;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeEgaisSaleChequesAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 22;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            CREATE TABLE inventory_egais_sale_cheque (
                reservation_id uuid PRIMARY KEY REFERENCES inventory_egais_sale_reservation(reservation_id),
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
                signature text NOT NULL DEFAULT ''
            );
            CREATE UNIQUE INDEX inventory_egais_sale_cheque_fiscal_number
                ON inventory_egais_sale_cheque(participant, fiscal_register, fiscal_shift, fiscal_document)
                WHERE state <> 'rejected';
            INSERT INTO inventory_schema VALUES (22);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<StoredEgaisCheque?> FindEgaisSaleChequeAsync(Guid actor, Guid receipt, Guid register, Guid reservation,
        Guid epoch, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await RequireRegisterEpochAsync(transaction, epoch, token);
        return await ReadEgaisChequeAsync(transaction, actor, receipt, register, reservation, token);
    }

    public Task<PendingEgaisCheque> StartEgaisSaleChequeAsync(Guid actor, Guid receipt, Guid register, Guid reservation, Guid epoch,
        SubmitEgaisSaleChequeRequest request, EgaisSaleDestination destination, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await RequireRegisterEpochAsync(transaction, epoch, token);
            var replay = await ReadEgaisChequeAsync(transaction, actor, receipt, register, reservation, token);
            if (replay is not null)
            {
                replay.RequireSameRequest(request);
                return new PendingEgaisCheque(replay.Cheque, null);
            }
            if (await ReadEgaisReservationAsync(transaction, actor, receipt, register, reservation, token) is not { Active: true } held)
            {
                throw Failure(StatusCode.FailedPrecondition, "A current EGAIS reservation is required.");
            }

            var reserved = ReserveEgaisSaleRequest.Parser.ParseFrom(held.Request);
            await RequireUnusedEgaisFiscalSlotAsync(transaction, destination.Participant, request.FiscalRegisterNumber,
                request.FiscalShiftNumber, request.FiscalDocumentNumber, token);
            var lines = reserved.Lines.Select(line => new SaleLineData(Guid.Parse(line.ProductId), line.QuantityMilli)).ToArray();
            await CheckRegisterSalePricingAsync(transaction, request.Pricing, lines, token);
            var document = await CreateEgaisSaleXmlAsync(transaction, receipt, reservation, request, reserved, destination, token);
            var bonusReservation = await ReserveEgaisBonusAsync(transaction, actor, receipt, register, reservation, epoch, request, reserved, token);
            await using var save = Command(transaction, """
                INSERT INTO inventory_egais_sale_cheque(reservation_id, participant, fiscal_register, fiscal_shift, fiscal_document,
                    request, document, state, bonus_reservation_id)
                VALUES ($1, $2, $3, $4, $5, $6, $7, 'sending', NULLIF($8, '')::uuid)
                ON CONFLICT DO NOTHING;
                """, reservation, destination.Participant, request.FiscalRegisterNumber, request.FiscalShiftNumber,
                request.FiscalDocumentNumber, request.ToByteArray(), document, bonusReservation);
            if (await save.ExecuteNonQueryAsync(token) != 1)
            {
                throw Failure(StatusCode.AlreadyExists, "This fiscal document number already has an EGAIS cheque.");
            }
            await using var protect = Command(transaction, """
                UPDATE inventory_egais_sale_reservation SET expires_at = 'infinity' WHERE reservation_id = $1;
                """, reservation);
            await protect.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, actor, "inventory.egais_cheque_started", receipt, token);
            return new PendingEgaisCheque(new EgaisSaleCheque
            {
                ReservationId = reservation.ToString(), ReceiptId = receipt.ToString(), Status = EgaisSaleChequeStatus.Sending
            }, document);
        }, token);

    public Task<EgaisSaleCheque> FinishEgaisSaleChequeAsync(Guid actor, Guid receipt, Guid register, Guid reservation,
        EgaisSaleTransportReply result) =>
        WriteAsync(async transaction =>
        {
            await CompleteEgaisSaleChequeAsync(transaction, actor, receipt, reservation, result, reviewed: false, CancellationToken.None);
            return (await ReadEgaisChequeAsync(transaction, actor, receipt, register, reservation, CancellationToken.None))!.Cheque;
        }, CancellationToken.None);

    private async Task CompleteEgaisSaleChequeAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid reservation,
        EgaisSaleTransportReply result, bool reviewed, CancellationToken token)
    {
        var state = EgaisTransportState(result.Status);
        await using var complete = Command(transaction, """
            UPDATE inventory_egais_sale_cheque SET state = $2, result_code = $3, verification_url = $4, signature = $5
            WHERE reservation_id = $1 AND (state = 'sending' OR ($6 AND state = 'unknown'));
            """, reservation, state, result.ResultCode, result.VerificationUrl, result.Signature, reviewed);
        if (await complete.ExecuteNonQueryAsync(token) == 1)
        {
            if (state == "rejected")
            {
                await using var release = Command(transaction, """
                    UPDATE inventory_egais_sale_reservation SET expires_at = statement_timestamp() WHERE reservation_id = $1;
                    """, reservation);
                await release.ExecuteNonQueryAsync(token);
                await ReleaseEgaisBonusAsync(transaction, actor, receipt, reservation, token);
            }
            await audit.AppendAsync(transaction, actor, "inventory.egais_cheque_" + state, receipt, token);
        }
    }

    private static async Task<StoredEgaisCheque?> ReadEgaisChequeAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt,
        Guid register, Guid reservation, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT held.receipt_id, held.register_id, held.cashier_id, c.request, c.state,
                c.started_at < statement_timestamp() - interval '45 seconds', c.result_code, c.verification_url, c.signature,
                EXISTS (SELECT 1 FROM inventory_egais_mark_sale sold WHERE sold.reservation_id = c.reservation_id),
                back.state, back.started_at < statement_timestamp() - interval '45 seconds', back.result_code, back.virtual_number
            FROM inventory_egais_sale_cheque c JOIN inventory_egais_sale_reservation held USING (reservation_id)
            LEFT JOIN inventory_egais_sale_cancellation back USING (reservation_id)
            WHERE c.reservation_id = $1;
            """, reservation);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }
        if (row.GetGuid(0) != receipt || row.GetGuid(1) != register || row.GetGuid(2) != actor)
        {
            throw Failure(StatusCode.PermissionDenied, "The EGAIS cheque belongs to another receipt, register or cashier.");
        }
        var state = ReadEgaisTransportState(row.GetString(4), row.GetBoolean(5));
        var cancellation = row.IsDBNull(10) ? EgaisSaleChequeStatus.Unspecified
            : ReadEgaisTransportState(row.GetString(10), row.GetBoolean(11));
        return new StoredEgaisCheque(row.GetFieldValue<byte[]>(3), new EgaisSaleCheque
        {
            ReceiptId = receipt.ToString(), ReservationId = reservation.ToString(), Status = state,
            ResultCode = EgaisTransportCode(state, row.GetString(6)),
            VerificationUrl = row.GetString(7), Signature = row.GetString(8), StockPosted = row.GetBoolean(9),
            CancellationStatus = cancellation,
            CancellationResultCode = row.IsDBNull(12) ? "" : EgaisTransportCode(cancellation, row.GetString(12)),
            CancellationDocumentNumber = row.IsDBNull(13) ? 0 : row.GetInt32(13)
        });
    }

    private static EgaisSaleChequeStatus ReadEgaisTransportState(string state, bool timedOut) => state switch
    {
        "signed" => EgaisSaleChequeStatus.Signed,
        "rejected" => EgaisSaleChequeStatus.Rejected,
        "cancelled" => EgaisSaleChequeStatus.Cancelled,
        "sending" when !timedOut => EgaisSaleChequeStatus.Sending,
        _ => EgaisSaleChequeStatus.Unknown
    };

    private static string EgaisTransportState(EgaisSaleChequeStatus status) => status switch
    {
        EgaisSaleChequeStatus.Signed => "signed",
        EgaisSaleChequeStatus.Rejected => "rejected",
        _ => "unknown"
    };

    private static string EgaisTransportCode(EgaisSaleChequeStatus state, string result) =>
        state == EgaisSaleChequeStatus.Unknown && result.Length == 0 ? "utm-interrupted" : result;

    private static async Task<byte[]> CreateEgaisSaleXmlAsync(NpgsqlTransaction transaction, Guid receipt, Guid reservation,
        SubmitEgaisSaleChequeRequest request, ReserveEgaisSaleRequest held, EgaisSaleDestination destination, CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT c.code, m.participant, p.id, COALESCE(p.barcode, ''),
                ARRAY(SELECT extra.barcode FROM inventory_product_barcode extra
                    WHERE extra.product_id = p.id AND extra.barcode ~ '^[0-9]+$'
                        AND length(extra.barcode) IN (8, 12, 13, 14)
                    ORDER BY extra.barcode LIMIT 2)
            FROM inventory_egais_reserved_mark c JOIN inventory_egais_mark m ON m.code = c.code
            JOIN inventory_lot l ON l.receipt_id = m.receipt_id AND l.egais_waybill_line = m.waybill_line
                AND l.transferred_from_lot_id IS NULL
            JOIN inventory_product p ON p.id = l.product_id
            WHERE c.reservation_id = $1;
            """, reservation);
        await using var rows = await query.ExecuteReaderAsync(token);
        var bottles = new List<(string Mark, Guid Product, string Ean)>();
        while (await rows.ReadAsync(token))
        {
            if (rows.GetString(1) != destination.Participant)
            {
                throw Failure(StatusCode.FailedPrecondition, "This UTM connection does not serve the participant on the reserved marks.");
            }
            var barcode = rows.GetString(3);
            if (barcode.Length is not (8 or 12 or 13 or 14) || !barcode.All(char.IsAsciiDigit))
            {
                var candidates = rows.GetFieldValue<string[]>(4);
                barcode = candidates.Length == 1 ? candidates[0] : "";
            }
            if (barcode.Length == 0)
            {
                throw Failure(StatusCode.FailedPrecondition, "Each marked product needs an unambiguous numeric EAN.");
            }
            var mark = rows.GetString(0);
            if (mark.Length > 255)
            {
                throw Failure(StatusCode.FailedPrecondition, "An EGAIS mark is too long for ChequeV3.");
            }
            bottles.Add((mark, rows.GetGuid(2), barcode));
        }
        if (bottles.Count == 0 || bottles.Count != held.Marks.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "The reservation has incomplete EGAIS mark data.");
        }

        XNamespace envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
        XNamespace cheque = "http://fsrar.ru/WEGAIS/ChequeV3";
        var positions = new XElement(cheque + "Content");
        var prices = request.Pricing.Lines.ToDictionary(line => Guid.Parse(line.ProductId), line => line.TotalKopecks);
        foreach (var group in bottles.OrderBy(bottle => bottle.Mark, StringComparer.Ordinal).GroupBy(bottle => bottle.Product))
        {
            var count = group.Count();
            if (prices[group.Key] < count)
            {
                throw Failure(StatusCode.FailedPrecondition, "The EGAIS cheque must have a positive price for each bottle.");
            }
            var index = 0;
            foreach (var bottle in group)
            {
                var amount = RegisterLinePricing.EgaisBottlePrice(prices[group.Key], count, index++);
                positions.Add(new XElement(cheque + "Bottle", new XElement(cheque + "Barcode", bottle.Mark),
                    new XElement(cheque + "EAN", bottle.Ean),
                    new XElement(cheque + "Price", (amount / 100m).ToString("F2", CultureInfo.InvariantCulture))));
            }
        }
        var document = new XElement(envelope + "Documents",
            new XAttribute(XNamespace.Xmlns + "ns", envelope), new XAttribute(XNamespace.Xmlns + "ck", cheque),
            new XAttribute("Version", "1.0"),
            new XElement(envelope + "Owner", new XElement(envelope + "FSRAR_ID", destination.Participant)),
            new XElement(envelope + "Document", new XElement(envelope + "ChequeV3", new XElement(cheque + "Identity", receipt),
                new XElement(cheque + "Header",
                    new XElement(cheque + "Date", destination.LocalTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
                    new XElement(cheque + "Kassa", request.FiscalRegisterNumber), new XElement(cheque + "Shift", request.FiscalShiftNumber),
                    new XElement(cheque + "Number", request.FiscalDocumentNumber), new XElement(cheque + "Type", "Продажа")),
                positions)));
        return Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting));
    }

    internal sealed record StoredEgaisCheque(byte[] Request, EgaisSaleCheque Cheque)
    {
        public void RequireSameRequest(SubmitEgaisSaleChequeRequest request)
        {
            if (!Request.AsSpan().SequenceEqual(request.ToByteArray()))
            {
                throw Failure(StatusCode.AlreadyExists, "The EGAIS cheque already has different data.");
            }
        }

        public void RequireSameFiscalSlot(CancelEgaisSaleChequeRequest request)
        {
            var signed = SubmitEgaisSaleChequeRequest.Parser.ParseFrom(Request);
            if (request.FiscalRegisterNumber != signed.FiscalRegisterNumber || request.FiscalShiftNumber != signed.FiscalShiftNumber
                || request.NextFiscalDocumentNumber != signed.FiscalDocumentNumber)
            {
                throw Failure(StatusCode.FailedPrecondition, "The next fiscal document must be the same as the number on the unissued cheque.");
            }
        }
    }

    internal sealed record PendingEgaisCheque(EgaisSaleCheque Cheque, byte[]? Document);
}
