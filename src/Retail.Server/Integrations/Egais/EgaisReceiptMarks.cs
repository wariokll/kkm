using System.Globalization;
using Grpc.Core;
using Npgsql;
using Retail.Egais.V1;
using Retail.Inventory;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed partial class EgaisInboxStore
{
    private async Task IndexHistoricalMarksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        while (true)
        {
            Guid act;
            Guid receipt;
            string participant;
            IReadOnlyList<EgaisReceiptMarks> marks;
            await using (var find = Command(connection, transaction, """
                SELECT a.id, a.stock_receipt_id, a.participant, d.projection, d.source_payload, a.request, a.stock_request
                FROM egais_waybill_act a JOIN egais_utm_document d ON d.id = a.waybill_id
                WHERE a.stock_receipt_id IS NOT NULL AND NOT a.stock_marks_indexed
                ORDER BY a.id LIMIT 1;
                """))
            await using (var row = await find.ExecuteReaderAsync())
            {
                if (!await row.ReadAsync())
                {
                    return;
                }
                act = row.GetGuid(0);
                receipt = row.GetGuid(1);
                participant = row.GetString(2);
                marks = AcceptedMarks(EgaisWaybill.Parser.ParseFrom(row.GetFieldValue<byte[]>(3)), row.GetFieldValue<byte[]>(4),
                    SubmitEgaisActRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(5)),
                    PostEgaisReceiptRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(6)), historical: true);
            }
            await inventoryReceipts.RecordMarksAsync(transaction, receipt, participant, marks, historical: true, CancellationToken.None);
            await using var remember = Command(connection, transaction, """
                UPDATE egais_waybill_act SET stock_marks_indexed = true WHERE id = $1;
                """, act);
            await remember.ExecuteNonQueryAsync();
        }
    }

    private static IReadOnlyList<EgaisReceiptMarks> AcceptedMarks(EgaisWaybill bill, byte[] rawXml, SubmitEgaisActRequest decision,
        PostEgaisReceiptRequest receipt, bool historical)
    {
        var scanned = UtmDocuments.ReadWaybillMarkLists(rawXml);
        var repeated = scanned.Values.SelectMany(codes => codes).GroupBy(code => code, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        if (!historical && repeated.Count != 0)
        {
            throw Failure(StatusCode.FailedPrecondition, "The waybill repeats an EGAIS mark.");
        }
        var difference = decision.Differences.ToDictionary(line => line.Identity, StringComparer.Ordinal);
        var positions = bill.Lines.ToDictionary(line => line.Identity, StringComparer.Ordinal);
        var result = new List<EgaisReceiptMarks>();
        foreach (var mapping in receipt.Lines)
        {
            if (!scanned.TryGetValue(mapping.Identity, out var sourceCodes) || sourceCodes.Length == 0)
            {
                continue;
            }
            var line = positions[mapping.Identity];
            var discrepancy = difference.GetValueOrDefault(mapping.Identity);
            var refused = discrepancy?.RefusedMarks.ToHashSet(StringComparer.Ordinal) ?? [];
            var quantity = decimal.Parse(discrepancy?.ActualQuantity ?? line.Quantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            var accepted = sourceCodes.Where(code => !refused.Contains(code)).ToArray();
            var validCodes = accepted.Where(code => code.Length is > 0 and <= 256 && !code.Any(char.IsControl))
                .Distinct(StringComparer.Ordinal).ToArray();
            var exact = line.UnitType == "Packed" && quantity == validCodes.Length && accepted.Length == validCodes.Length
                && !sourceCodes.Any(repeated.Contains);
            if (!historical && line.UnitType == "Packed" && !exact)
            {
                throw Failure(StatusCode.FailedPrecondition, "The accepted bottle count does not match the waybill marks.");
            }
            result.Add(new EgaisReceiptMarks(line.Identity, Guid.Parse(mapping.ProductId), validCodes, !exact));
        }
        return result;
    }
}
