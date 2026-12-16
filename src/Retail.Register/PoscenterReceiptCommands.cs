using System.Text;

namespace Retail.Register;

internal sealed class PoscenterReceiptCommands(object instance, Action<int, string> check)
{
    public const int MaxMarkLength = 250;
    private dynamic Driver => instance;

    public void ValidateMarkingConfiguration()
    {
        check((int)Driver.FNGetExpirationTime(), "Чтение номера регистрации ККТ");
        if ((int)Driver.RegistrationNumber <= 0)
        {
            throw new PoscenterException("Нет действующей регистрации ККТ для маркированной продажи.");
        }

        Driver.TagNumber = 1209;
        check((int)Driver.FNRequestRegistrationTLV(), "Чтение версии ФФД для маркированной продажи");
        var format = string.Concat(((string)Driver.TLVDataHex).Where(character => !char.IsWhiteSpace(character)));
        // Tag 1209 in little-endian TLV, one byte, value 4 (FFD 1.2).
        if (!string.Equals(format, "B904010004", StringComparison.OrdinalIgnoreCase))
        {
            throw new PoscenterException("Для маркированной продажи ККТ должна быть зарегистрирована на ФФД 1.2.");
        }
    }

    public void ClearMarkingBuffer() => check((int)Driver.FNMarkingClearBuffer(), "Очистка буфера маркировки");

    public void Prepare(CashReceipt receipt, FiscalMarkedPosition[] marked, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var isReturn = receipt.OriginalReceiptId.HasValue;
        if (marked.Length != 0)
        {
            ClearMarkingBuffer();
            for (var index = 0; index < marked.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                VerifyMark(marked[index].DataMatrix, index + 1, isReturn);
            }
        }

        Driver.CheckType = isReturn ? 2 : 0;
        check((int)Driver.OpenCheck(), "Открытие чека");
        var markIndex = 0;
        foreach (var line in receipt.Lines)
        {
            if (line.MarkingCodes is not { Count: > 0 } marks)
            {
                foreach (var position in PoscenterReceipt.Positions(line))
                {
                    token.ThrowIfCancellationRequested();
                    WritePosition(position, isReturn, marked.Length == 0 ? null : MeasureUnit(line.Product));
                }
                continue;
            }

            var tax = PoscenterReceipt.Tax(line.Price);
            for (var index = 0; index < marks.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var mark = marked[markIndex++];
                WritePosition(new PoscenterReceiptPosition(line.Product.Name, 1000, mark.TotalKopecks, mark.TotalKopecks,
                    mark.VatKopecks, tax), isReturn, measureUnit: 0, mark);
            }
        }
        Driver.UserAttributeName = "Retail receipt ID";
        Driver.UserAttributeValue = receipt.Id.ToString("N");
        check((int)Driver.FNSendUserAttribute(), "Идентификатор чека");
    }

    private void VerifyMark(string scan, int expectedCount, bool isReturn)
    {
        Driver.CheckItemMode = 0;
        Driver.BarcodeHex = Hex(scan);
        Driver.ItemStatus = isReturn ? 3 : 1;
        Driver.MeasureUnit = 0;
        Driver.DivisionalQuantity = false;
        Driver.Quantity = 1m;
        check((int)Driver.FNCheckItemBarcode2(), "Проверка кода маркировки фискальным накопителем");
        if ((int)Driver.MarkingType2 is < 1 or > 5 || (int)Driver.KMServerErrorCode != 0
            || ((int)Driver.KMServerCheckingStatus & 15) != 15)
        {
            check((int)Driver.FNDeclineMarkingCode(), "Отказ от кода маркировки");
            throw new PoscenterException("ФН не подтвердил код маркировки. Проверьте код и связь ККТ с системой маркировки.");
        }
        check((int)Driver.FNAcceptMarkingCode(), "Сохранение проверки маркировки в ФН");
        check((int)Driver.FNGetMarkingCodeWorkStatus(), "Чтение состояния буфера маркировки");
        if ((int)Driver.MCCheckResultSavedCount != expectedCount)
        {
            throw new PoscenterException("ФН не сохранил результат проверки маркировки.");
        }
    }

    private void WritePosition(PoscenterReceiptPosition position, bool isReturn, int? measureUnit, FiscalMarkedPosition? mark = null)
    {
        Driver.CheckType = isReturn ? 2 : 1;
        Driver.Price = position.PriceKopecks / 100m;
        Driver.Quantity = position.QuantityMilli / 1000m;
        Driver.Summ1Enabled = true;
        Driver.Summ1 = position.TotalKopecks / 100m;
        Driver.Tax1 = position.Tax;
        Driver.TaxValueEnabled = true;
        Driver.TaxValue = position.VatKopecks / 100m;
        Driver.Department = 1;
        Driver.PaymentTypeSign = 4;
        Driver.PaymentItemSign = mark is null ? 1 : 33;
        Driver.StringForPrinting = position.Name;
        if (measureUnit is { } unit)
        {
            Driver.MeasureUnit = unit;
            Driver.DivisionalQuantity = false;
        }
        check((int)Driver.FNOperation(), "Позиция чека");
        if (mark is null)
        {
            return;
        }

        if (!isReturn)
        {
            WriteIndustryTag(1262, mark.IndustryAuthority);
            WriteIndustryTag(1263, mark.IndustryDocumentDate);
            WriteIndustryTag(1264, mark.IndustryDocumentNumber);
            WriteIndustryTag(1265, mark.IndustryValue);
        }
        Driver.BarcodeHex = Hex(mark.DataMatrix);
        Driver.MCOSUSign = false;
        check((int)Driver.FNSendItemBarcode(), "Привязка кода маркировки к позиции");
        if ((int)Driver.MarkingType2 is < 1 or > 5 || (int)Driver.KMServerErrorCode != 0
            || ((int)Driver.KMServerCheckingStatus & 15) != 15)
        {
            throw new PoscenterException("ККТ не подтвердила маркировку позиции чека.");
        }
    }

    private void WriteIndustryTag(int tag, string value)
    {
        Driver.TagNumber = tag;
        Driver.TagType = 7;
        Driver.TagValueStr = value;
        check((int)Driver.FNSendTagOperation(), "Отраслевой реквизит позиции");
    }

    private static string Hex(string scan) => BitConverter.ToString(Encoding.ASCII.GetBytes(scan)).Replace('-', ' ');

    private static int MeasureUnit(BasketProduct product) => product.Unit.Trim().TrimEnd('.').ToLowerInvariant() switch
    {
        "г" or "g" => 10,
        "кг" or "kg" => 11,
        "т" or "t" => 12,
        "мл" or "ml" => 40,
        "л" or "l" => 41,
        "м" or "m" => 22,
        _ => product.QuantityDecimals == 0 ? 0 : 255
    };
}
