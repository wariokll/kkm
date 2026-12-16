using Retail.Reception.V1;

namespace Retail.BackOffice.Desktop;

internal enum ReceptionTask
{
    None, Ordinary, Specialized
}

internal sealed record ReceptionAction(ReceptionTask Category, string Systems = "")
{
    internal string Detail(ReceptionRecord record, bool clerk) => Category switch
    {
        ReceptionTask.Specialized =>
            $"Нужна специализированная проверка: {Systems}. Обычная приёмка недоступна.",
        ReceptionTask.Ordinary when !clerk => "Документ ожидает действий товароведа. Для вашей роли доступен просмотр.",
        ReceptionTask.Ordinary when record.Lines.Any(line =>
            !record.ProductIds.TryGetValue(line.SupplierSku, out var product) || string.IsNullOrEmpty(product))
            => "Следующий шаг: сопоставьте позиции поставщика с товарами.",
        ReceptionTask.Ordinary => "Следующий шаг: введите фактическое количество и сверьте его с УПД.",
        _ when record.Simulation => "Эмуляция: к учёту не принимается и действий не требует.",
        _ => ""
    };
}

internal static class ReceptionQueue
{
    // ListReceipts omits line items; these summary fields are populated by the existing journal API.
    internal static ReceptionAction ActionFor(ReceptionRecord record)
    {
        if (record.Simulation || record.Status != "pending") return new(ReceptionTask.None);
        List<string> systems = [];
        if (record.EgaisStatus == "manual_review_required") systems.Add("ЕГАИС");
        if (record.MarkingStatus == "manual_review_required") systems.Add("Честный знак");
        if (record.MercuryStatus == "manual_review_required") systems.Add("Меркурий");
        return systems.Count == 0 ? new(ReceptionTask.Ordinary)
            : new(ReceptionTask.Specialized, string.Join(", ", systems));
    }

    internal static (ReceptionRecord Record, ReceptionAction Action)[] Select(
        IEnumerable<ReceptionRecord> records, bool actionOnly) =>
        records.Select(record => (Record: record, Action: ActionFor(record)))
            .Where(row => !actionOnly || row.Action.Category != ReceptionTask.None)
            .OrderBy(row => row.Action.Category == ReceptionTask.None)
            .ThenByDescending(row => row.Record.Position)
            .ToArray();
}
