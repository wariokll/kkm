using System.Globalization;
using System.Numerics;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Egais.V1;
using Retail.Inventory;
using Retail.Inventory.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed partial class EgaisInboxStore
{
    public async Task<PostEgaisReceiptReply> PostReceiptAsync(UtmConnection source, Guid id, Guid actor,
        PostEgaisReceiptRequest request, CancellationToken token)
    {
        var mapping = NormalizeReceipt(source, id, request);
        var parameters = mapping.ToByteArray();
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);

        EgaisAct act;
        SubmitEgaisActRequest decision;
        await using (var query = FindAct(connection, transaction, source, id))
        await using (var row = await query.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw Failure(StatusCode.NotFound, "The act does not exist.");
            }
            act = ReadAct(row, 0);
            if (act.StockReceiptId.Length != 0)
            {
                if (!row.GetFieldValue<byte[]>(13).AsSpan().SequenceEqual(parameters))
                {
                    throw Failure(StatusCode.AlreadyExists, "The act already has a receipt with different parameters.");
                }
                return new PostEgaisReceiptReply { DocumentId = act.StockReceiptId, Duplicate = true };
            }
            if (act.Status != EgaisActStatus.Confirmed || act.Decision is not (EgaisActDecision.Accept or EgaisActDecision.Differences))
            {
                throw Failure(StatusCode.FailedPrecondition, "A confirmed acceptance is required before posting stock.");
            }
            decision = SubmitEgaisActRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(10));
        }

        EgaisWaybill bill;
        byte[] sourceXml;
        await using (var query = FindWaybill(connection, transaction, source, Guid.Parse(act.WaybillId)))
        await using (var row = await query.ExecuteReaderAsync(token))
        {
            bill = await row.ReadAsync(token) ? ReadWaybill(row) : throw new InvalidDataException("The act has no waybill.");
            if (bill.Summary.Status != EgaisWaybillStatus.PendingAcceptance || bill.Summary.RegistrationId != act.RegistrationId)
            {
                throw Failure(StatusCode.FailedPrecondition, "The waybill registration requires review.");
            }
            sourceXml = row.GetFieldValue<byte[]>(21);
        }

        var receiptId = Guid.CreateVersion7();
        var receipt = new PostReceiptRequest
        {
            DocumentId = receiptId.ToString(), WarehouseId = mapping.WarehouseId, SupplierId = mapping.SupplierId
        };
        var references = new List<EgaisLotReference>();
        var products = mapping.Lines.ToDictionary(line => line.Identity, StringComparer.Ordinal);
        var accepted = decision.Differences.ToDictionary(line => line.Identity, line => line.ActualQuantity, StringComparer.Ordinal);
        foreach (var line in bill.Lines)
        {
            var quantity = accepted.GetValueOrDefault(line.Identity, line.Quantity);
            if (quantity == "0")
            {
                continue;
            }
            if (!products.Remove(line.Identity, out var item))
            {
                throw Failure(StatusCode.InvalidArgument, "Every accepted waybill line requires a stock mapping.");
            }
            receipt.Lines.Add(new ReceiptLine
            {
                ProductId = item.ProductId, QuantityMilli = QuantityMilli(line, quantity, item.StockUnitsPerWaybillUnit),
                UnitCostKopecks = item.UnitCostKopecks, ExpirationDate = item.ExpirationDate
            });
            references.Add(new EgaisLotReference(act.RegistrationId, line.RegisteredForm2, line.AlcoholCode, line.Identity));
        }
        if (products.Count != 0 || receipt.Lines.Count == 0)
        {
            throw Failure(StatusCode.InvalidArgument, "Map only accepted waybill lines with a positive quantity.");
        }
        var marks = AcceptedMarks(bill, sourceXml, decision, mapping, historical: false);

        var posted = await inventoryReceipts.PostAsync(transaction, actor, receipt, references, token);
        if (posted.Duplicate)
        {
            throw new InvalidDataException("The generated receipt ID is already in use.");
        }
        await inventoryReceipts.RecordMarksAsync(transaction, receiptId, source.ParticipantId, marks, historical: false, token);
        await using var link = Command(connection, transaction, """
            UPDATE egais_waybill_act SET stock_receipt_id = $2, stock_request = $3, stock_marks_indexed = true WHERE id = $1;
            """, id, receiptId, parameters);
        try
        {
            await link.ExecuteNonQueryAsync(token);
        }
        catch (PostgresException problem) when (problem.SqlState == PostgresErrorCodes.UniqueViolation
            && problem.ConstraintName == "egais_posted_registration")
        {
            throw Failure(StatusCode.AlreadyExists, "This participant's waybill already has a stock receipt.");
        }
        await transaction.CommitAsync(token);
        return new PostEgaisReceiptReply { DocumentId = receipt.DocumentId };
    }

    private static PostEgaisReceiptRequest NormalizeReceipt(UtmConnection source, Guid id, PostEgaisReceiptRequest request)
    {
        if (request.Lines.Count is < 1 or > 1000)
        {
            throw Failure(StatusCode.InvalidArgument, "Provide one mapping per accepted waybill line.");
        }
        var canonical = new PostEgaisReceiptRequest
        {
            Connection = source.Name, ActId = id.ToString(),
            WarehouseId = StockId(request.WarehouseId, "warehouse_id").ToString(), SupplierId = StockId(request.SupplierId, "supplier_id").ToString()
        };
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in request.Lines.OrderBy(line => line.Identity, StringComparer.Ordinal))
        {
            if (line.Identity.Length is 0 or > 80 || !identities.Add(line.Identity) || !line.HasUnitCostKopecks
                || line.ExpirationDate.Length > 10 || line.StockUnitsPerWaybillUnit.Length is 0 or > 28
                || !decimal.TryParse(line.StockUnitsPerWaybillUnit, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                    out var factor) || factor <= 0)
            {
                throw Failure(StatusCode.InvalidArgument, "Provide a unique line identity, unit cost and positive conversion factor.");
            }
            canonical.Lines.Add(new EgaisReceiptLineMapping
            {
                Identity = line.Identity, ProductId = StockId(line.ProductId, "product_id").ToString(),
                StockUnitsPerWaybillUnit = factor.ToString("0.############################", CultureInfo.InvariantCulture),
                UnitCostKopecks = line.UnitCostKopecks, ExpirationDate = line.ExpirationDate
            });
        }
        return canonical;
    }

    internal static Guid StockId(string value, string field) =>
        Guid.TryParseExact(value, "D", out var id) && id.Version == 7 ? id
            : throw Failure(StatusCode.InvalidArgument, $"{field} must be a UUIDv7.");

    private static long QuantityMilli(EgaisWaybillLine line, string quantity, string factor)
    {
        if (line.UnitType is not ("Packed" or "Unpacked"))
        {
            throw Failure(StatusCode.FailedPrecondition, "The waybill line requires a recognized unit type.");
        }
        var packed = line.UnitType == "Packed";
        if (packed && factor != "1")
        {
            throw Failure(StatusCode.InvalidArgument, "A packed line requires a conversion factor of one.");
        }
        // Multiply the decimal values exactly before testing stock precision.
        var (amount, amountScale) = DecimalDigits(quantity);
        var (multiplier, multiplierScale) = DecimalDigits(factor);
        var units = BigInteger.DivRem(amount * multiplier * (packed ? 1 : 1000),
            BigInteger.Pow(10, amountScale + multiplierScale), out var remainder);
        var milli = packed ? units * 1000 : units;
        if (!remainder.IsZero || milli <= 0 || milli > long.MaxValue)
        {
            throw Failure(StatusCode.InvalidArgument, "The accepted quantity is outside stock limits or requires rounding.");
        }
        return (long)milli;
    }

    private static (BigInteger Digits, int Scale) DecimalDigits(string value)
    {
        var point = value.IndexOf('.');
        return (BigInteger.Parse(value.Replace(".", "", StringComparison.Ordinal), CultureInfo.InvariantCulture),
            point < 0 ? 0 : value.Length - point - 1);
    }
}
