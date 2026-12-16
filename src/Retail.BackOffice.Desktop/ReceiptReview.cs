using Retail.Reception.V1;

namespace Retail.BackOffice.Desktop;

internal sealed record ReceiptReview(bool CanPost, List<string> Rows)
{
    internal static ReceiptReview Compare(ReceptionRecord record, IReadOnlyDictionary<string, long> actual)
    {
        List<string> results = [];
        var expected = new Dictionary<string, long>();
        var label = new Dictionary<string, string>();
        var ready = record.Status == "pending" && !record.Simulation && record.Lines.Count != 0;
        if (!ready) results.Add("Проведение недоступно: документ не ожидает приёмки или это эмуляция.");
        foreach (var line in record.Lines)
        {
            if (line.RegulatorySystems.Count != 0)
            {
                results.Add($"{line.SupplierSku}: требуется специализированная приёмка.");
                ready = false;
            }
            if (!record.ProductIds.TryGetValue(line.SupplierSku, out var product) || string.IsNullOrEmpty(product))
            {
                results.Add($"{line.SupplierSku}: нет сопоставления.");
                ready = false;
                continue;
            }
            if (!expected.TryAdd(product, line.QuantityMilli))
            {
                results.Add($"{line.SupplierSku}: требуется разбор повторного товара.");
                ready = false;
            }
            label[product] = line.SupplierSku;
        }
        foreach (var id in expected.Keys.Union(actual.Keys))
        {
            var book = expected.GetValueOrDefault(id);
            var fact = actual.GetValueOrDefault(id);
            if (book != fact || !expected.ContainsKey(id)) ready = false;
            results.Add($"{label.GetValueOrDefault(id, id)}   ·   УПД {book / 1000m:0.###}   ·   факт {fact / 1000m:0.###}" +
                $"   ·   {(fact - book) / 1000m:+0.###;-0.###;0}");
        }
        return new ReceiptReview(ready, results);
    }
}
