namespace Retail.BackOffice;

internal static class OpeningQuality
{
    internal static OpeningPackage RemoveExactCopies(OpeningPackage package, out int removed)
    {
        if (package.Lots is null) { removed = 0; return package; }
        var unique = new HashSet<OpeningLot>();
        var rows = new List<OpeningLot>();
        foreach (var lot in package.Lots)
        {
            // Null/incomplete lines must still fail validation, not disappear here.
            if (lot is null || unique.Add(lot)) rows.Add(lot!);
        }
        removed = package.Lots.Length - rows.Count;
        return package with { Lots = rows.ToArray() };
    }

    internal static int Write(OpeningPackage package, string output)
    {
        var overview = new Sheet("Качество пакета", ["Показатель", "Значение"]);
        var errors = new Sheet("Ошибки", ["Требуется исправить"]);
        var duplicates = new Sheet("Дубли и совпадения", ["Тип", "Ключ", "Строки пакета", "Артикулы", "Решение"]);
        var inventory = new Sheet("Итоги по единицам", ["Ед.", "Карточки", "Партии", "Количество", "Стоимость, ₽"]);
        var indexed = (package.Lots ?? []).Select((lot, index) => (lot,index))
            .Where(item => item.lot is not null).ToArray();
        var validation = package.Errors().ToArray();
        foreach (var problem in validation) errors.Add(problem);
        foreach (var group in indexed.GroupBy(row => (row.lot.Product,row.lot.Lot)).Where(group => group.Count() > 1))
        {
            var exact = group.Select(row => row.lot).Distinct().Count() == 1;
            duplicates.Add(exact ? "Точный повтор строки" : "Конфликт одной партии",
                $"{group.Key.Product} / {group.Key.Lot}", Numbers(group.Select(row => row.index)), group.Key.Product,
                exact ? "Проверьте источник; можно убрать только точные копии." : "Вручную проверьте партию; не складывайте автоматически.");
        }
        foreach (var group in indexed.Where(row => !string.IsNullOrEmpty(row.lot.Barcode))
                     .GroupBy(row => row.lot.Barcode).Where(group => group.Select(row => row.lot.Product).Distinct().Count() > 1))
            duplicates.Add("Один штрихкод у разных артикулов", group.Key, Numbers(group.Select(row => row.index)),
                Products(group.Select(row => row.lot)), "Исправьте соответствие в исходнике. Автослияния нет.");

        foreach (var group in indexed.Where(row => !string.IsNullOrWhiteSpace(row.lot.Name))
                     .GroupBy(row => row.lot.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Select(row => row.lot.Product).Distinct().Count() > 1))
            duplicates.Add("Похожие карточки", group.Key, Numbers(group.Select(row => row.index)),
                Products(group.Select(row => row.lot)), "Предупреждение: совпало название, идентификаторы сохранены.");

        foreach (var group in indexed.GroupBy(row => row.lot.Unit).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var withinLimits = group.All(row => row.lot.QuantityMilli is > 0 and <= 1_000_000_000_000 &&
                row.lot.UnitCostKopecks is >= 0 and <= 1_000_000_000_000);
            inventory.Add(group.Key, group.Select(row => row.lot.Product).Distinct().Count(), group.Count(),
                withinLimits ? group.Sum(row => (decimal)row.lot.QuantityMilli) / 1000m : null,
                withinLimits ? group.Sum(row => (decimal)row.lot.QuantityMilli * row.lot.UnitCostKopecks / 100000m) : null);
        }

        overview.Add("Источник", package.Source);
        overview.Add("Склад", package.Warehouse);
        overview.Add("Строки", package.Lots?.Length ?? 0);
        overview.Add("Ошибки, блокирующие импорт", validation.Length);
        overview.Add("Группы совпадений", duplicates.Rows.Count);
        overview.Add("Партий без штрихкода", indexed.Count(row => string.IsNullOrEmpty(row.lot.Barcode)));
        overview.Add("Примечание", "Итоги до исправлений, включая дубли. Это не основание для проведения.");
        Export.Write(output, [overview,errors,duplicates,inventory]);
        Console.WriteLine($"Ошибок {errors.Rows.Count}; групп совпадений {duplicates.Rows.Count}. Отчёт сохранён.");
        return validation.Length == 0 ? 0 : 3;

        static string Numbers(IEnumerable<int> indices) => Summarize(indices.Select(index => (index + 1).ToString()));
        static string Products(IEnumerable<OpeningLot> lots) => Summarize(lots.Select(lot => lot.Product).Distinct());
        static string Summarize(IEnumerable<string> values)
        {
            var selected = values.Take(31).ToArray();
            return string.Join(", ", selected.Take(30).Select(s => s is { Length: > 160 } ? s[..160] : s))
                + (selected.Length > 30 ? ", …" : "");
        }
    }
}
