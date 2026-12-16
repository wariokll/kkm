using System.Collections.Concurrent;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed partial class UtmEmulator
{
    public const string ChequeMark = "FIXTURE-CHEQUE-MARK-1";
    public const string SecondChequeMark = "FIXTURE-CHEQUE-MARK-2";
    public const string CashChequeMark = "FIXTURE-CASH-MARK";
    public const string UncertainCashChequeMark = "FIXTURE-CASH-MARK-UNCERTAIN";
    public const string CancelChequeMark = "FIXTURE-CASH-MARK-CANCEL";
    public const string UncertainCancellationMark = "FIXTURE-CASH-MARK-CANCEL-UNCERTAIN";
    public const string CardChequeMark = "FIXTURE-CARD-MARK";
    public const string CardCancelledChequeMark = "FIXTURE-CARD-MARK-CANCEL";
    public const string BonusChequeMark = "FIXTURE-BONUS-MARK";
    public const string UncertainBonusChequeMark = "FIXTURE-BONUS-MARK-UNCERTAIN";
    public const string CardRefundChequeMark = "FIXTURE-CARD-REFUND";
    public const string UncertainCardRefundChequeMark = "FIXTURE-CARD-REFUND-UNCERTAIN";
    public const string ChequeEan = "4601234567893";
    public const string ChequeSignature = "1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF"
        + "1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF";
    public const string ChequeUrl = "https://check.example.invalid/fixture/cheque";

    private readonly ConcurrentQueue<XElement> _cheques = new();
    private readonly ConcurrentDictionary<Guid, RetainedCheque> _retainedCheques = new();
    public IReadOnlyCollection<XElement> Cheques => _cheques.ToArray();
    public TaskCompletionSource CashChequeArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource CashChequeReplyReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource CashCancellationArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource CashCancellationReplyReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _cashChequeAttempts;
    private int _cardChequeAttempts;
    private int _bonusChequeAttempts;
    private int _fiscalReturnAttempts;

    public RetainedCheque RetainedChequeFor(Guid identity) => _retainedCheques[identity];

    private void MapChequeRoutes(WebApplication app)
    {
        app.MapPost("/xml", async (HttpContext http) =>
        {
            if (http.Request.Query["type"] != "ChequeV3" || !http.Request.HasFormContentType)
            {
                return Results.BadRequest();
            }
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (form.Files.GetFile("xml_file") is not { } part)
            {
                return Results.BadRequest();
            }
            using var stream = new MemoryStream();
            await part.CopyToAsync(stream, http.RequestAborted);
            var bytes = stream.ToArray();
            stream.Position = 0;
            var document = await XElement.LoadAsync(stream, LoadOptions.None, http.RequestAborted);
            _cheques.Enqueue(document);
            XNamespace envelope = Envelope;
            XNamespace ns = "http://fsrar.ru/WEGAIS/ChequeV3";
            var cheque = document.Element(envelope + "Document")?.Element(envelope + "ChequeV3");
            var mark = (string?)cheque?.Element(ns + "Content")?.Element(ns + "Bottle")?.Element(ns + "Barcode");
            var number = (int?)cheque?.Element(ns + "Header")?.Element(ns + "Number");
            if (mark == ChequeMark && number >= 6)
            {
                if ((string?)cheque?.Element(ns + "Header")?.Element(ns + "Type") == "Возврат")
                {
                    if (number == 8)
                    {
                        http.Abort();
                        return Results.Empty;
                    }
                    if (Interlocked.Increment(ref _fiscalReturnAttempts) == 1)
                    {
                        return Xml("<A><error>Невалидные марки: [fixture]</error><ver>2</ver></A>");
                    }
                }
                return Signed();
            }
            if (mark is CardRefundChequeMark or UncertainCardRefundChequeMark)
            {
                if (mark == UncertainCardRefundChequeMark && (string?)cheque?.Element(ns + "Header")?.Element(ns + "Type") == "Возврат")
                {
                    RetainCheque(cheque!, ns, bytes, approved: true);
                    http.Abort();
                    return Results.Empty;
                }
                return Signed();
            }
            if (mark == BonusChequeMark)
            {
                if ((string?)cheque?.Element(ns + "Header")?.Element(ns + "Type") == "Продажа"
                    && Interlocked.Increment(ref _bonusChequeAttempts) == 1)
                {
                    return Xml("<A><error>Невалидные марки: [fixture]</error><ver>2</ver></A>");
                }
                return Signed();
            }
            if (mark == UncertainBonusChequeMark)
            {
                RetainCheque(cheque!, ns, bytes, approved: false);
                http.Abort();
                return Results.Empty;
            }
            if (mark is CardChequeMark or CardCancelledChequeMark)
            {
                if (mark == CardCancelledChequeMark && number < 2_000_000_000
                    && (string?)cheque?.Element(ns + "Header")?.Element(ns + "Type") == "Возврат")
                {
                    RetainCheque(cheque!, ns, bytes, approved: true);
                    http.Abort();
                    return Results.Empty;
                }
                if (mark == CardChequeMark && (string?)cheque?.Element(ns + "Header")?.Element(ns + "Type") == "Продажа"
                    && Interlocked.Increment(ref _cardChequeAttempts) == 1)
                {
                    return Xml("<A><error>Невалидные марки: [fixture]</error><ver>2</ver></A>");
                }
                return Signed();
            }
            if (mark is CancelChequeMark or UncertainCancellationMark)
            {
                if ((string?)cheque?.Element(ns + "Header")?.Element(ns + "Type") == "Возврат")
                {
                    if (mark == UncertainCancellationMark)
                    {
                        http.Abort();
                        return Results.Empty;
                    }
                    CashCancellationArrived.TrySetResult();
                    await CashCancellationReplyReady.Task.WaitAsync(http.RequestAborted);
                }
                return Signed();
            }
            if (mark == CashChequeMark)
            {
                if (Interlocked.Increment(ref _cashChequeAttempts) == 1)
                {
                    return Xml("<A><error>Невалидные марки: [fixture]</error><ver>2</ver></A>");
                }
                CashChequeArrived.TrySetResult();
                await CashChequeReplyReady.Task.WaitAsync(http.RequestAborted);
                return Signed();
            }
            if (mark == UncertainCashChequeMark)
            {
                RetainCheque(cheque!, ns, bytes, approved: true);
                http.Abort();
                return Results.Empty;
            }
            if (number == 1)
            {
                return Results.Text("<A><error>Невалидные марки: [fixture]</error><ver>2</ver></A>", "application/xml");
            }
            if (number == 3)
            {
                http.Abort();
                return Results.Empty;
            }
            if (number == 4)
            {
                return Xml("<result><number>1</number><text>Проверка не пройдена: тестовый отказ</text></result>");
            }
            if (number != 2)
            {
                return Results.StatusCode(503);
            }
            return Signed();
        });
    }

    private void RetainCheque(XElement cheque, XNamespace ns, byte[] document, bool approved)
    {
        var id = Guid.Parse(cheque.Element(ns + "Identity")!.Value);
        var response = approved
            ? new XElement("A", new XElement("url", $"{ChequeUrl}?id={id:D}&cn={Recipient}"), new XElement("sign", ChequeSignature),
                new XElement("ver", "2"))
            : new XElement("A", new XElement("error", "Невалидные марки: [fixture]"), new XElement("ver", "2"));
        _retainedCheques[id] = new RetainedCheque(document, Encoding.UTF8.GetBytes(response.ToString(SaveOptions.DisableFormatting)));
    }

    public sealed record RetainedCheque(byte[] Request, byte[] Response);

    private static IResult Signed() => Xml($"<A><url>{ChequeUrl}</url><sign>{ChequeSignature}</sign><ver>2</ver></A>");
}
