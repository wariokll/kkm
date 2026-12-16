using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private const string ChequeReviewFields = """
        s.kind, s.operation_id, s.receipt_id, s.register_id, s.participant, s.fiscal_register, s.fiscal_shift, s.fiscal_document,
        s.state, s.started_at < statement_timestamp() - interval '45 seconds', s.result_code,
        extract(epoch FROM s.started_at)::bigint, r.reviewer_id, r.note, extract(epoch FROM r.reviewed_at)::bigint
        """;
    private const string ChequeReviewSource = """
        FROM inventory_egais_cheque_review_source s
        LEFT JOIN inventory_egais_cheque_review r ON r.kind = s.kind AND r.operation_id = s.operation_id
        """;

    private static async Task InitializeEgaisChequeReviewsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 28;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            CREATE TABLE inventory_egais_cheque_review (
                kind integer NOT NULL CHECK (kind BETWEEN 1 AND 3),
                operation_id uuid NOT NULL,
                reviewer_id uuid NOT NULL REFERENCES access_user(id),
                note text NOT NULL,
                reply_xml bytea NOT NULL,
                reviewed_at timestamptz NOT NULL DEFAULT statement_timestamp(),
                PRIMARY KEY (kind, operation_id)
            );
            CREATE VIEW inventory_egais_cheque_review_source AS
                SELECT 1 AS kind, c.reservation_id AS operation_id, h.receipt_id, h.register_id, c.reservation_id,
                    c.participant, c.fiscal_register, c.fiscal_shift, c.fiscal_document, c.state, c.result_code,
                    c.started_at, c.document, c.verification_url
                FROM inventory_egais_sale_cheque c JOIN inventory_egais_sale_reservation h USING (reservation_id)
                UNION ALL
                SELECT 2, b.id, h.receipt_id, h.register_id, b.reservation_id, c.participant, c.fiscal_register, c.fiscal_shift,
                    b.virtual_number, b.state, b.result_code, b.started_at, b.document, b.verification_url
                FROM inventory_egais_sale_cancellation b JOIN inventory_egais_sale_cheque c USING (reservation_id)
                JOIN inventory_egais_sale_reservation h USING (reservation_id)
                UNION ALL
                SELECT 3, r.receipt_id, r.receipt_id, r.register_id, NULL::uuid, r.participant, r.fiscal_register, r.fiscal_shift,
                    r.fiscal_document, r.state, r.result_code, r.started_at, r.document, r.verification_url
                FROM inventory_egais_return_cheque r;
            INSERT INTO inventory_schema VALUES (28);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<ListPendingEgaisChequeReviewsReply> ListPendingEgaisChequeReviewsAsync(int offset, int pageSize, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var query = Command(transaction, $"""
            SELECT {ChequeReviewFields} {ChequeReviewSource}
            WHERE s.state = 'unknown' OR (s.state = 'sending' AND s.started_at < statement_timestamp() - interval '45 seconds')
            ORDER BY s.started_at, s.kind, s.operation_id
            LIMIT $1 OFFSET $2;
            """, pageSize + 1, offset);
        var result = new ListPendingEgaisChequeReviewsReply();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (result.Items.Count == pageSize)
            {
                result.HasMore = true;
                break;
            }
            result.Items.Add(ReadChequeReview(rows));
        }
        result.NextOffset = offset + result.Items.Count;
        return result;
    }

    public async Task<EgaisChequeReview> GetEgaisChequeReviewAsync(EgaisChequeReviewKind kind, Guid operation, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        return (await FindChequeReviewAsync(transaction, kind, operation, token)).Review;
    }

    public Task<EgaisChequeReview> ReconcileEgaisChequeAsync(Guid actor, EgaisChequeReviewKind kind, Guid operation,
        ReconcileEgaisChequeRequest request, EgaisSaleTransportReply result, string note, CancellationToken token) =>
        WriteAsync(async transaction =>
    {
        var stored = await FindChequeReviewAsync(transaction, kind, operation, token);
        var review = stored.Review;
        if (!review.DocumentXml.Span.SequenceEqual(request.DocumentXml.Span))
        {
            throw Failure(StatusCode.FailedPrecondition, "The original XML does not match the saved EGAIS operation.");
        }
        if (stored.Reply is { } recorded)
        {
            if (!recorded.AsSpan().SequenceEqual(request.ReplyXml.Span) || review.EvidenceNote != note)
            {
                throw Failure(StatusCode.AlreadyExists, "This operation already has different review evidence.");
            }
            return review;
        }
        if (review.Status != EgaisSaleChequeStatus.Unknown)
        {
            throw Failure(StatusCode.FailedPrecondition, "Review is available only for operations with an unknown outcome.");
        }
        if (result.Status == EgaisSaleChequeStatus.Signed)
        {
            await CheckReviewedEgaisUrlAsync(transaction, kind, operation, review.ParticipantId, result.VerificationUrl, token);
        }

        var receipt = Guid.Parse(review.ReceiptId);
        switch (kind)
        {
            case EgaisChequeReviewKind.Sale:
                await CompleteEgaisSaleChequeAsync(transaction, actor, receipt, operation, result, reviewed: true, token);
                break;
            case EgaisChequeReviewKind.Cancellation:
                await CompleteEgaisSaleCancellationAsync(transaction, actor, receipt, stored.Reservation!.Value, result, reviewed: true, token);
                break;
            case EgaisChequeReviewKind.Return:
                await CompleteEgaisReturnChequeAsync(transaction, actor, receipt, result, reviewed: true, token);
                break;
        }
        await using var store = Command(transaction, """
            INSERT INTO inventory_egais_cheque_review(kind, operation_id, reviewer_id, note, reply_xml) VALUES ($1, $2, $3, $4, $5);
            """, (int)kind, operation, actor, note, request.ReplyXml.ToByteArray());
        await store.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, actor, "inventory.egais_cheque_reviewed", operation, token);
        return (await FindChequeReviewAsync(transaction, kind, operation, token)).Review;
    }, token);

    private static async Task CheckReviewedEgaisUrlAsync(NpgsqlTransaction transaction, EgaisChequeReviewKind kind, Guid operation,
        string participant, string url, CancellationToken token)
    {
        var query = QueryHelpers.ParseQuery(new Uri(url).Query);
        if (query.TryGetValue("cn", out var names)
            && (names.Count != 1 || names[0] is { Length: 12 } number && number.All(char.IsAsciiDigit) && number != participant))
        {
            throw Failure(StatusCode.FailedPrecondition, "The UTM reply refers to a different participant.");
        }
        await using var used = Command(transaction, """
            SELECT 1 FROM inventory_egais_cheque_review_source
            WHERE verification_url = $1 AND (kind <> $2 OR operation_id <> $3) LIMIT 1;
            """, url, (int)kind, operation);
        if (await used.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "The UTM verification URL already belongs to another operation.");
        }
    }

    private static async Task<StoredChequeReview> FindChequeReviewAsync(NpgsqlTransaction transaction, EgaisChequeReviewKind kind,
        Guid operation, CancellationToken token)
    {
        await using var query = Command(transaction, $"""
            SELECT {ChequeReviewFields}, s.document, s.reservation_id, r.reply_xml {ChequeReviewSource}
            WHERE s.kind = $1 AND s.operation_id = $2;
            """, (int)kind, operation);
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The EGAIS operation does not exist.");
        }
        var review = ReadChequeReview(row);
        review.DocumentXml = ByteString.CopyFrom(row.GetFieldValue<byte[]>(15));
        return new StoredChequeReview(review, row.IsDBNull(16) ? null : row.GetGuid(16),
            row.IsDBNull(17) ? null : row.GetFieldValue<byte[]>(17));
    }

    private static EgaisChequeReview ReadChequeReview(NpgsqlDataReader row)
    {
        var status = ReadEgaisTransportState(row.GetString(8), row.GetBoolean(9));
        return new EgaisChequeReview
        {
            Key = new EgaisChequeReviewKey { Kind = (EgaisChequeReviewKind)row.GetInt32(0), OperationId = row.GetGuid(1).ToString() },
            ReceiptId = row.GetGuid(2).ToString(), RegisterId = row.GetGuid(3).ToString(), ParticipantId = row.GetString(4),
            FiscalRegisterNumber = row.GetString(5), FiscalShiftNumber = row.GetInt32(6), DocumentNumber = row.GetInt32(7),
            Status = status, ResultCode = EgaisTransportCode(status, row.GetString(10)), StartedAtUnixSeconds = row.GetInt64(11),
            ReviewedBy = row.IsDBNull(12) ? "" : row.GetGuid(12).ToString(), EvidenceNote = row.IsDBNull(13) ? "" : row.GetString(13),
            ReviewedAtUnixSeconds = row.IsDBNull(14) ? 0 : row.GetInt64(14)
        };
    }

    private sealed record StoredChequeReview(EgaisChequeReview Review, Guid? Reservation, byte[]? Reply);
}
