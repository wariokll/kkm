using System.Globalization;
using System.Numerics;
using Npgsql;
using Retail.Egais.V1;
using Retail.Inventory;

namespace Retail.Server.Integrations.Egais;

internal sealed partial class EgaisInboxStore
{
    private static async Task<Dictionary<Guid, Dictionary<string, EgaisReceiptLineMapping>>> ReadRegisterMappingsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<EgaisStockBalance> stock, CancellationToken token)
    {
        var ids = stock.Select(line => line.ReceiptId).Distinct().ToArray();
        await using var find = Command(connection, transaction, """
            SELECT stock_receipt_id, stock_request FROM egais_waybill_act WHERE stock_receipt_id = ANY($1);
            """, ids);
        await using var rows = await find.ExecuteReaderAsync(token);
        var result = new Dictionary<Guid, Dictionary<string, EgaisReceiptLineMapping>>();
        while (await rows.ReadAsync(token))
        {
            var request = PostEgaisReceiptRequest.Parser.ParseFrom(rows.GetFieldValue<byte[]>(1));
            result.Add(rows.GetGuid(0), request.Lines.ToDictionary(line => line.Identity, StringComparer.Ordinal));
        }
        return result;
    }

    private async Task<UtmRegisterComparison> CompareRegisterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] warehouses, UtmRegisterReply reply, CancellationToken token)
    {
        var stock = await inventoryReceipts.ReadBalancesAsync(transaction, warehouses, token);
        var mappings = await ReadRegisterMappingsAsync(connection, transaction, stock, token);
        var local = stock.ToLookup(line => (line.Form2, line.AlcoholCode));
        var external = reply.Rows.ToDictionary(line => (line.Form2, line.AlcoholCode));
        var result = new UtmRegisterComparison { EgaisBalanceAt = reply.ReportedAt };
        foreach (var key in external.Keys.Union(local.Select(group => group.Key))
            .OrderBy(key => key.Form2, StringComparer.Ordinal).ThenBy(key => key.AlcoholCode, StringComparer.Ordinal))
        {
            var remote = external.GetValueOrDefault(key);
            var active = local[key].Where(line => line.QuantityMilli != 0).ToArray();
            if (remote is null && active.Length == 0)
            {
                continue;
            }
            var comparison = new EgaisRegisterLine { Form2Id = key.Form2, AlcoholCode = key.AlcoholCode, EgaisQuantity = remote?.Quantity ?? "" };
            result.Lines.Add(comparison);
            if (!local.Contains(key))
            {
                comparison.Status = EgaisRegisterLineStatus.OnlyEgais;
                continue;
            }
            var candidates = active.Length == 0 ? local[key] : active;
            var units = candidates.Select(line => mappings.GetValueOrDefault(line.ReceiptId)?.GetValueOrDefault(line.WaybillLine))
                .Select(line => (line?.ProductId, line?.StockUnitsPerWaybillUnit)).Distinct().ToArray();
            if (units is not [( { } product, { } factor)])
            {
                comparison.Status = EgaisRegisterLineStatus.MappingConflict;
                continue;
            }
            comparison.ProductId = product;
            comparison.WarehouseQuantityMilli = active.Sum(line => line.QuantityMilli);
            var (quantity, scale) = DecimalDigits(remote?.Quantity ?? "0");
            var (conversion, conversionScale) = DecimalDigits(factor);
            var externalUnits = quantity * conversion;
            var externalScale = scale + conversionScale;
            comparison.EgaisQuantityInStockUnits = FormatRegisterUnits(externalUnits, externalScale);
            comparison.Status = remote is null ? EgaisRegisterLineStatus.OnlyWarehouse
                : externalUnits * 1000 == comparison.WarehouseQuantityMilli * BigInteger.Pow(10, externalScale)
                    ? EgaisRegisterLineStatus.Matched : EgaisRegisterLineStatus.QuantityDiffers;
        }
        return result;
    }

    private static string FormatRegisterUnits(BigInteger value, int scale)
    {
        var digits = value.ToString(CultureInfo.InvariantCulture);
        if (scale == 0)
        {
            return digits;
        }
        digits = digits.PadLeft(scale + 1, '0');
        return digits.Insert(digits.Length - scale, ".").TrimEnd('0').TrimEnd('.');
    }
}
