using System.Globalization;
using System.Text;
using System.Xml;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

internal sealed record OrdinaryLotLabel(string WarehouseId, string Warehouse, string ProductId, string Product,
    long LotId, DateOnly OperationalDate, DateOnly? Expiration, string Code)
{
    internal static OrdinaryLotLabel Create(string warehouseId, string warehouse, string productId, string product,
        long lotId, string date, GetOrdinaryExpiryLotForLabelReply offered, ResolveOrdinaryExpiryLotReply verified)
    {
        if (offered.WarehouseId != warehouseId || offered.ProductId != productId || offered.OperationalDate != date
            || offered.Lot is not { FreeQuantityMilli: > 0 } lot || lot.LotId != lotId
            || verified.OperationalDate != date || !lot.Equals(verified.Lot) || !IsCodeFor(lot.LotCode,lotId)
            || !ParseDate(date,out var operationalDate))
        {
            throw new InvalidDataException("Сервер не подтвердил точный код выбранной партии. Обновите список.");
        }

        DateOnly? expiration = null;
        if (lot.ExpirationDate != "")
        {
            if (!ParseDate(lot.ExpirationDate,out var parsed))
                throw new InvalidDataException("Сервер вернул некорректный срок. Этикетка не создана.");
            expiration = parsed;
        }
        var expectedStatus = expiration is null ? StockLotExpiryStatus.Undated
            : expiration < operationalDate ? StockLotExpiryStatus.Expired : StockLotExpiryStatus.DatedNotExpired;
        if (lot.Status != expectedStatus)
            throw new InvalidDataException("Сервер вернул несовместимый статус срока. Этикетка не создана.");

        return new(warehouseId,warehouse,productId,product,lotId,operationalDate,expiration,lot.LotCode);
    }

    private static bool ParseDate(string date,out DateOnly value) =>
        DateOnly.TryParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out value);

    internal static bool IsCodeFor(string code,long lot)
    {
        if (lot <= 0 || code.Length is < 39 or > 57 || !code.StartsWith("LOT1:",StringComparison.Ordinal)
            || code[37] != ':' || !code.AsSpan(38).SequenceEqual(lot.ToString(CultureInfo.InvariantCulture)))
        {
            return false;
        }
        var nonZero = false;
        foreach (var character in code.AsSpan(5,32))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
            nonZero |= character != '0';
        }
        return nonZero;
    }

    internal string Svg()
    {
        if (!IsCodeFor(Code,LotId)) throw new InvalidDataException("Некорректный внутренний код LOT1.");
        const string ns = "http://www.w3.org/2000/svg";
        var text = new StringBuilder();
        using var xml = XmlWriter.Create(text,new XmlWriterSettings { OmitXmlDeclaration = true });
        xml.WriteStartElement("svg",ns);
        xml.WriteAttributeString("width","85mm");
        xml.WriteAttributeString("height","94mm");
        xml.WriteAttributeString("viewBox","0 0 540 596");
        xml.WriteAttributeString("role","img");
        xml.WriteElementString("title",ns,"Учебная этикетка учётной партии LOT1");
        xml.WriteElementString("desc",ns,$"UUID склада: {WarehouseId}; UUID товара: {ProductId}; партия: {LotId}");

        xml.WriteStartElement("rect",ns);
        xml.WriteAttributeString("width","540");
        xml.WriteAttributeString("height","596");
        xml.WriteAttributeString("fill","white");
        xml.WriteEndElement();

        Text(32,23,"УЧЕБНАЯ ЭТИКЕТКА LOT1","bold");
        Text(66,20,Truncate(Product,44),"bold");
        Text(92,16,Truncate("Склад: " + Warehouse,50));
        Text(119,17,$"Партия №{LotId} · срок: {Expiration?.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture) ?? "не задан"}");
        Text(144,15,"Дата сравнения сроков: " + OperationalDate.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture));

        // 4 blank modules on each side, an integer scale, white backing and no external content.
        xml.WriteStartElement("g",ns);
        xml.WriteAttributeString("transform","translate(106 163) scale(8)");
        xml.WriteAttributeString("shape-rendering","crispEdges");
        xml.WriteStartElement("path",ns);
        xml.WriteAttributeString("id","lot1-qr");
        xml.WriteAttributeString("fill","black");
        xml.WriteAttributeString("d",LotLabelQr.Path(Code));
        xml.WriteEndElement();
        xml.WriteEndElement();

        Text(516,13,Code,family:"monospace",center:true);
        Text(551,16,"Не КМ, не UPC/EAN и не разрешение на продажу.",center:true);
        Text(576,14,"Только для проверки выбранной учётной партии.",center:true);
        xml.WriteEndElement();
        xml.Flush();
        return text.ToString();

        void Text(int y,int size,string value,string? weight = null,string family = "sans-serif",bool center = false)
        {
            xml.WriteStartElement("text",ns);
            xml.WriteAttributeString("x",center ? "270" : "22");
            xml.WriteAttributeString("y",y.ToString(CultureInfo.InvariantCulture));
            xml.WriteAttributeString("font-size",size.ToString(CultureInfo.InvariantCulture));
            xml.WriteAttributeString("font-family",family);
            if (weight is not null) xml.WriteAttributeString("font-weight",weight);
            if (center) xml.WriteAttributeString("text-anchor","middle");
            xml.WriteString(value);
            xml.WriteEndElement();
        }

        static string Truncate(string value,int length)
        {
            var runes = value.EnumerateRunes().Take(length+1).ToArray();
            return string.Concat(runes.Take(length).Select(r =>
                r.IsBmp && (!XmlConvert.IsXmlChar((char)r.Value) || char.IsControl((char)r.Value)) ? " " : r.ToString()))
                + (runes.Length > length ? "…" : "");
        }
    }
}
