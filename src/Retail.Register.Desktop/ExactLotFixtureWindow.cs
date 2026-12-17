#if EXACT_LOT_FIXTURE
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.ExactLot.Fixture.V1;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

internal sealed class ExactLotFixtureWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly ExactLotFixtureOptions options;
    private readonly ExactLotFixtureJournal journal;
    private readonly ExactLotFixtureChannel channel;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBox quantity = Id(new TextBox { Name = "AddQuantity", Text = "1", MinWidth = 160 }, "ExactFixtureQuantity");
    private readonly TextBlock scope = Label("ExactFixtureScope");
    private readonly TextBlock details = Label("ExactFixtureDetails");
    private readonly TextBlock status = Label("ExactFixtureStatus");
    private readonly TextBox receipt = Id(new TextBox { IsReadOnly = true, IsVisible = false }, "ExactFixtureReceipt");
    private readonly Button connect;
    private readonly Button manual;
    private readonly Button scan;
    private readonly Button advance;
    private readonly Button cancel;
    private readonly Button restart;
    private CapabilityReply? bound;
    private RegisterLotSelection? selected;
    private ExactLotFixtureIntent? intent;
    private Guid draftId = Guid.CreateVersion7();
    private bool busy;
    private bool blocked;

    internal static Window CreateFromEnvironment()
    {
        try { return new ExactLotFixtureWindow(ExactLotFixtureOptions.Read()); }
        catch (Exception error) when (error is IOException or ArgumentException or FormatException or UnauthorizedAccessException or SqliteException)
        {
            var message = error is InvalidDataException ? error.Message : "Не удалось открыть отдельные настройки и журнал учебного стенда.";
            return new Window { Title = "Учебный перевод недоступен", Width = 520, Height = 210, Content = new TextBlock
                { Text = message + " Обычная касса не запущена.", Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap } };
        }
    }

    internal ExactLotFixtureWindow(ExactLotFixtureOptions options, HttpMessageHandler? transport = null)
    {
        this.options = options;
        journal = new(options);
        intent = journal.Read(); // A mismatched or unrelated local journal fails before sending credentials anywhere.
        channel = new(options, transport);
        Title = "Учебный перевод остатка — без оплаты/чека";
        Width = 800; Height = 600; MinWidth = 620; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        scope.Text = "Подключение не проверено. Рабочая касса, платежи и ККТ недоступны в этом окне.";
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(receipt, "UUID учебного перевода");
        AutomationProperties.SetName(quantity, "Учебное количество к переводу");
        connect = Button("Проверить стенд", "ExactFixtureConnect", () => Run(async token =>
        {
            var cap = await Probe(token);
            bound = cap;
            scope.Text = $"Синтетический склад · {cap.ProductName}\n" +
                $"Склад {Short(cap.WarehouseId)} · касса {Short(cap.RegisterId)} · кассир {Short(cap.CashierId)}";
            status.Text = intent is null ? "Выберите партию двумя доступными способами. Оплаты нет."
                : "Найден сохранённый UUID. Продолжение использует только его и исходные реквизиты.";
        }));
        manual = Button("Выбрать партию вручную…", "ExactFixtureManual", () => Choose(LotExpiryInteractionMode.ManualSelection));
        scan = Button("Сканировать LOT1…", "ExactFixtureScan", () => Choose(LotExpiryInteractionMode.InternalLotCode));
        advance = Button("Подготовить учебный перевод", "ExactFixtureAdvance", () => Run(Advance));
        advance.Classes.Add("primary");
        cancel = Button("Отменить учебный резерв", "ExactFixtureCancel", () => Run(Cancel));
        restart = Button("Новый учебный перевод", "ExactFixtureRestart", () => Run(_ =>
        {
            if (intent is { Phase: ExactLotPhase.Done or ExactLotPhase.Cancelled } completed)
            {
                journal.ClearCompleted(completed);
                intent = null;
                selected = null;
                draftId = Guid.CreateVersion7();
                status.Text = "Выберите партию для нового учебного UUID.";
            }
            return Task.CompletedTask;
        }));
        quantity.TextChanged += (_, _) => { selected = null; Display(); };
        var main = new StackPanel { Spacing = 9, Children =
        {
            scope, connect, new TextBlock { Text = "Количество учебного перевода", Classes = { "sectionTitle" } }, quantity,
            new WrapPanel { Children = { manual, scan } }, details, receipt, status
        }};
        var body = new ScrollViewer { Content = main, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { restart, cancel, advance } };
        Grid.SetRow(body, 1); Grid.SetRow(footer, 2);
        Content = new Border { Classes = { "registerShell" }, Margin = new Thickness(12), Padding = new Thickness(16), Child =
            new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10, Children =
            {
                new TextBlock { Text = Title, Classes = { "screenTitle" }, TextWrapping = TextWrapping.Wrap }, body, footer
            }} };
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        Closed += (_, _) => { lifetime.Cancel(); channel.Dispose(); lifetime.Dispose(); };
        Display();
    }

    private static string Short(string id) => id[^8..];
    private static T Id<T>(T control, string id) where T : Control { AutomationProperties.SetAutomationId(control, id); return control; }
    private static TextBlock Label(string id) => Id(new TextBlock { TextWrapping = TextWrapping.Wrap }, id);
    private static Button Button(string name, string id, Func<Task> command)
    {
        var button = Id(new Button { Content = name, MinHeight = 48, Margin = new Thickness(0, 0, 7, 5) }, id);
        button.Click += async (_, _) => await command();
        return button;
    }

    private void Display()
    {
        var ready = bound is not null && !busy && !blocked;
        connect.IsEnabled = !busy;
        quantity.IsEnabled = ready && intent is null;
        manual.IsEnabled = scan.IsEnabled = ready && intent is null && Quantity(bound!) is not null;
        receipt.IsVisible = intent is not null;
        receipt.Text = intent?.Request.ReceiptId ?? "";
        restart.IsVisible = intent?.Phase is ExactLotPhase.Done or ExactLotPhase.Cancelled;
        restart.IsEnabled = ready;
        cancel.IsVisible = intent?.Phase is ExactLotPhase.Prepared or ExactLotPhase.CancelPending;
        if (intent?.Phase == ExactLotPhase.BeginPending) cancel.IsVisible = true;
        cancel.IsEnabled = ready;
        cancel.Content = intent?.Phase is ExactLotPhase.BeginPending ? "Сверить начало / отменить резерв…" : "Отменить учебный резерв";
        advance.IsVisible = !restart.IsVisible && intent?.Phase != ExactLotPhase.CancelPending;
        advance.IsEnabled = ready && (intent is not null || selected is not null);
        advance.Content = intent?.Phase switch
        {
            ExactLotPhase.Draft => "Повторить подготовку этого UUID",
            ExactLotPhase.Prepared => "Начать учебный перевод",
            ExactLotPhase.BeginPending => "Повторить учебное начало",
            ExactLotPhase.Begun => "Выполнить учебное движение",
            ExactLotPhase.CommitPending => "Повторить движение этого UUID",
            _ => "Подготовить учебный перевод"
        };
        if (intent?.Quote is { } quote && quote.Lines.Count == 1)
        {
            var line = quote.Lines[0];
            var price = line.HasStandardUnitAmountKopecks
                ? new RegisterLotPricePreview(line.StandardUnitAmountKopecks, line.UnitAmountKopecks).Describe()
                : $"Обычная цена {Money(line.UnitAmountKopecks)} за ед.";
            var next = intent.Phase switch
            {
                ExactLotPhase.Prepared or ExactLotPhase.BeginPending => "При начале стенд снова сверит цену и НДС. При изменении нужен новый расчёт.",
                ExactLotPhase.Begun or ExactLotPhase.CommitPending or ExactLotPhase.Done => "Цена после начала не пересчитывается.",
                _ => "Учебная котировка. Реальная цена и чек не устанавливаются."
            };
            var priceHeading = intent.Phase switch
            {
                ExactLotPhase.Prepared => "Расчёт до начала",
                ExactLotPhase.Begun or ExactLotPhase.CommitPending or ExactLotPhase.Done => "Зафиксировано после начала",
                _ => "Сохранённый учебный расчёт"
            };
            details.Text = $"Партия №{line.Selection.LotId} · {Units(line.Selection.QuantityMilli)} ед.\n" +
                $"{priceHeading}: {price} ({(line.PriceIncludesVat ? "с НДС" : "без НДС")})\n" +
                $"Учебная сумма {Money(quote.TotalKopecks)} · НДС {Money(line.VatKopecks)} · дата {quote.WarehouseLocalDate}\n{next}";
        }
        else if (intent is { } draft && draft.Request.Lines.Count == 1)
            details.Text = $"Учебный UUID закреплён за партией №{draft.Request.Lines[0].LotId}. Цена ещё не подтверждена.";
        else details.Text = selected is { } choice ? $"Выбрана партия №{choice.LotId}. " + (choice.PricePreview is { } preview
                ? $"Справочно с НДС: {preview.Describe()} Сервер заново проверит цену при подготовке и начале."
                : "Цена ещё не подтверждена.")
            : "Партия не выбрана. Код и ручной выбор указывают учётную партию, а не физическую упаковку.";
    }

    private long? Quantity(CapabilityReply cap)
    {
        try
        {
            var value = StockWindow.ParseQuantity(quantity.Text);
            var step = cap.QuantityDecimals switch { 0 => 1000, 1 => 100, 2 => 10, 3 => 1, _ => 0 };
            return step != 0 && value <= 1_000_000_000L && value % step == 0 ? value : null;
        }
        catch (BasketException) { return null; }
    }

    private async Task Run(Func<CancellationToken, Task> work)
    {
        if (busy) return;
        busy = true;
        Display();
        try { await work(lifetime.Token); }
        catch (RpcException error)
        {
            status.Text = error.StatusCode switch
            {
                StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.Unimplemented =>
                    "Учебный сервис не подтвердил доступ. Проверьте конфигурацию; рабочий сервер не используется.",
                StatusCode.FailedPrecondition => "Стенд отклонил шаг: проверьте срок, цену, остаток и состояние резерва. Цена и UUID не подменены. Если перевод не начат, сверку можно закончить и подготовить новый UUID.",
                StatusCode.AlreadyExists => "Конфликт учебного UUID. Не заменяйте его без сверки состояния стенда.",
                _ => "Нет подтверждения от стенда. Повторяйте только сохранённый шаг с тем же UUID."
            };
        }
        catch (Exception error) when (error is InvalidDataException or SqliteException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            status.Text = error is InvalidDataException ? error.Message : "Не подтвердились учебный журнал или ответ. Повторяйте только сохранённый шаг.";
        }
        finally { busy = false; Display(); }
    }

    private async Task<CapabilityReply> Probe(CancellationToken token)
    {
        var cap = await channel.Api.CapabilityAsync(new(), channel.Call(token));
        try
        {
            options.RequireBound(cap);
            if (!Guid.TryParseExact(cap.ProductId, "D", out var sku) || sku == Guid.Empty || sku.ToString() != cap.ProductId
                || string.IsNullOrWhiteSpace(cap.ProductName) || cap.QuantityDecimals is < 0 or > 3)
                throw new InvalidDataException("Учебный хост не подтвердил товар и единицу.");
            _ = OperationalDate(cap.WarehouseLocalDate);
            if (intent is { } current) ValidateIntent(cap, current);
            blocked = false;
            return cap;
        }
        catch (InvalidDataException) { blocked = true; bound = null; selected = null; throw; }
    }

    private Task Choose(LotExpiryInteractionMode mode) => Run(async token =>
    {
        if (bound is null || blocked || intent is not null) return;
        var cap = bound = await Probe(token);
        if (Quantity(cap) is not { } amount) return;
        var context = new RegisterLotContext(draftId, cap.WarehouseId, cap.ProductId, amount, OperationalDate(cap.WarehouseLocalDate), mode);
        selected = null;
        // The metadata belongs to the exact response row instance, not a mutable dictionary by lot ID.
        // A delayed/cancelled reply cannot overwrite the price displayed for a newer row for the same lot.
        var previews = new ConditionalWeakTable<OrdinaryExpiryLot, RegisterLotPricePreview>();
        OrdinaryExpiryLot Map(PreviewLot lot)
        {
            var row = ToPreview(lot);
            if (lot.HasStandardUnitAmountKopecks && lot.StandardUnitAmountKopecks > 0)
            {
                var markdown = lot.HasMarkdownUnitAmountKopecks && lot.MarkdownUnitAmountKopecks > 0
                    && lot.MarkdownUnitAmountKopecks < lot.StandardUnitAmountKopecks
                    && Guid.TryParseExact(lot.MarkdownId, "D", out var markdownId) && markdownId != Guid.Empty
                    ? (long?)lot.MarkdownUnitAmountKopecks : null;
                if ((!lot.HasMarkdownUnitAmountKopecks && lot.MarkdownId.Length == 0) || markdown is not null)
                    previews.Add(row, new RegisterLotPricePreview(lot.StandardUnitAmountKopecks, markdown));
            }
            return row;
        }
        var dialog = new RegisterLotPreviewWindow(context, cap.ProductName, "Синтетический склад", "ед.",
            async (_, ct) =>
            {
                var current = await Probe(ct);
                RequireContext(current, context);
                var data = await channel.Api.ListPreviewLotsAsync(new()
                { WarehouseId = context.WarehouseId, RegisterId = cap.RegisterId, ProductId = context.ProductId }, channel.Call(ct));
                var reply = new ListOrdinaryExpiryLotsReply { OperationalDate = data.WarehouseLocalDate };
                reply.Lots.AddRange(data.Lots.Where(lot => lot.FreeQuantityMilli > 0).Select(Map));
                return reply;
            }, async (code, ct) =>
            {
                var current = await Probe(ct);
                RequireContext(current, context);
                var lot = await channel.Api.ResolvePreviewLotAsync(new()
                { WarehouseId = context.WarehouseId, RegisterId = cap.RegisterId, ProductId = context.ProductId, Code = code }, channel.Call(ct));
                if (lot.FreeQuantityMilli <= 0) throw new RpcException(new Status(StatusCode.NotFound, "No free fixture stock."));
                return new ResolveOrdinaryExpiryLotReply { OperationalDate = lot.WarehouseLocalDate, Lot = Map(lot) };
            }, lot => previews.TryGetValue(lot, out var preview) ? preview : null);
        RegisterNumberEntry.FitHeight(dialog, this);
        var reviewed = await dialog.ShowDialog<RegisterLotSelection?>(this);
        if (!blocked && reviewed?.Context == context && Quantity(cap) == amount) selected = reviewed;
        status.Text = selected is null ? "Партия не выбрана." : "Партия выбрана только для учебной подготовки; ничего не зарезервировано.";
    });

    private async Task Advance(CancellationToken token)
    {
        if (bound is null || blocked) return;
        var cap = bound = await Probe(token);
        if (intent is null)
        {
            if (selected is not { } pick || Quantity(cap) != pick.Context.QuantityMilli) return;
            RequireContext(cap, pick.Context);
            intent = journal.Create(new PrepareRequest
            {
                ReceiptId = pick.Context.ReceiptId.ToString(), WarehouseId = cap.WarehouseId, RegisterId = cap.RegisterId,
                Lines = { new SelectedLot { ProductId = pick.Context.ProductId, LotId = pick.LotId, QuantityMilli = pick.Context.QuantityMilli } }
            });
        }
        var current = intent;
        var call = channel.Call(token);
        if (current.Phase == ExactLotPhase.Draft)
        {
            var quote = await channel.Api.PrepareAsync(current.Request, call);
            CheckQuote(current.Request, cap, quote, SaleState.Prepared);
            intent = journal.Advance(current, ExactLotPhase.Prepared, quote);
            status.Text = "Стенд подготовил учебный резерв. UUID, партия, количество, цены, НДС и claim сохранены локально до начала.";
        }
        else if (current.Phase is ExactLotPhase.Prepared or ExactLotPhase.BeginPending)
        {
            if (current.Phase == ExactLotPhase.Prepared) intent = current = journal.Advance(current, ExactLotPhase.BeginPending);
            var answer = await channel.Api.BeginAsync(Claim(current), call);
            RequireExactQuote(current, answer, SaleState.Begun);
            intent = journal.Advance(current, ExactLotPhase.Begun, answer);
            status.Text = "Начато на стенде. Денег и ККТ нет. Следующий шаг запишет только учебное движение.";
        }
        else if (current.Phase is ExactLotPhase.Begun or ExactLotPhase.CommitPending)
        {
            if (current.Phase == ExactLotPhase.Begun) intent = current = journal.Advance(current, ExactLotPhase.CommitPending);
            var answer = await channel.Api.CommitEmulatedAsync(Claim(current), call);
            RequireExactQuote(current, answer, SaleState.CommittedEmulated);
            intent = journal.Advance(current, ExactLotPhase.Done, answer);
            status.Text = "Учебное движение подтверждено. Оплаты, фискального чека и записи в журнале кассы нет.";
        }
    }

    private async Task Cancel(CancellationToken token)
    {
        if (bound is null || blocked || intent is not { } current) return;
        var cap = bound = await Probe(token);
        var call = channel.Call(token);
        if (current.Phase == ExactLotPhase.BeginPending)
        {
            // Prepare with the already persisted UUID/body is a server-side exact replay, not a new receipt.
            var observed = await channel.Api.PrepareAsync(current.Request, call);
            if (observed.State == SaleState.Begun)
            {
                RequireExactQuote(current, observed, SaleState.Begun);
                intent = journal.Advance(current, ExactLotPhase.Begun, observed);
                status.Text = "Стенд уже начал перевод. Отменять нельзя; завершайте тот же UUID.";
                return;
            }
            CheckQuote(current.Request, cap, observed, SaleState.Prepared);
            RequireExactQuote(current, observed, SaleState.Prepared);
            intent = journal.Advance(current, ExactLotPhase.Prepared, observed);
            status.Text = "Начало не зафиксировано. Теперь учебный резерв можно отменить отдельной кнопкой.";
            return;
        }
        if (current.Phase == ExactLotPhase.Prepared) intent = current = journal.Advance(current, ExactLotPhase.CancelPending);
        if (current.Phase != ExactLotPhase.CancelPending) return;
        var answer = await channel.Api.CancelBeforeBeginAsync(Claim(current), call);
        RequireExactQuote(current, answer, SaleState.Cancelled);
        intent = journal.Advance(current, ExactLotPhase.Cancelled, answer);
        status.Text = "Учебный резерв отменён; товар не списан.";
    }

    private static void ValidateIntent(CapabilityReply cap, ExactLotFixtureIntent pending)
    {
        if (!Guid.TryParseExact(pending.Request.ReceiptId, "D", out var receiptId) || receiptId == Guid.Empty
            || pending.Request.WarehouseId != cap.WarehouseId || pending.Request.RegisterId != cap.RegisterId
            || pending.Request.Lines.Count != 1 || pending.Request.Lines[0].ProductId != cap.ProductId
            || pending.Request.Lines[0].LotId < 1 || pending.Request.Lines[0].QuantityMilli is < 1 or > 1_000_000_000)
            throw new InvalidDataException("Сохранённый учебный UUID не совпадает с контекстом стенда.");
        if (pending.Quote is { } quote)
            CheckQuote(pending.Request, cap, quote, pending.Phase switch
            {
                ExactLotPhase.Prepared or ExactLotPhase.BeginPending or ExactLotPhase.CancelPending => SaleState.Prepared,
                ExactLotPhase.Begun or ExactLotPhase.CommitPending => SaleState.Begun,
                ExactLotPhase.Done => SaleState.CommittedEmulated,
                ExactLotPhase.Cancelled => SaleState.Cancelled,
                _ => SaleState.Unspecified
            });
    }

    private static void CheckQuote(PrepareRequest request, CapabilityReply cap, SaleQuote quote, SaleState state)
    {
        if (quote.State != state || quote.Claim.Length != 32 || quote.ReceiptId != request.ReceiptId || quote.WarehouseId != cap.WarehouseId
            || quote.RegisterId != cap.RegisterId || quote.CashierId != cap.CashierId || quote.Lines.Count != 1
            || !request.Lines[0].Equals(quote.Lines[0].Selection) || quote.TotalKopecks != quote.Lines[0].TotalKopecks
            || quote.TotalKopecks <= 0 || !Guid.TryParseExact(quote.Lines[0].PriceId, "D", out var priceId) || priceId == Guid.Empty
            || !Guid.TryParseExact(quote.Lines[0].VatRateId, "D", out var vatId) || vatId == Guid.Empty
            || quote.Lines[0].VatKopecks < 0 || quote.Lines[0].VatKopecks > quote.TotalKopecks
            || quote.Lines[0].VatRateBasisPoints is < 0 or > 10000 || !ValidMarkdown(quote.Lines[0]))
            throw new InvalidDataException("Стенд вернул несовпадающий учебный UUID, партию, цену или состояние. Движение не подтверждено.");
        _ = OperationalDate(quote.WarehouseLocalDate);
    }

    private static bool ValidMarkdown(QuotedLot line) => line.UnitAmountKopecks > 0 && (line.HasStandardUnitAmountKopecks
        ? line.PriceIncludesVat && line.StandardUnitAmountKopecks > line.UnitAmountKopecks && Guid.TryParseExact(line.MarkdownId, "D", out var id) && id != Guid.Empty
        : line.MarkdownId.Length == 0);

    private static ClaimRequest Claim(ExactLotFixtureIntent intent) => new()
    { ReceiptId = intent.Request.ReceiptId, Claim = intent.Quote!.Claim };
    private static void RequireExactQuote(ExactLotFixtureIntent intent, SaleQuote answer, SaleState state)
    {
        var expected = intent.Quote!.Clone();
        expected.State = state;
        if (!expected.Equals(answer)) throw new InvalidDataException("Реквизиты не совпали с журналом. Учебный этап не подтверждён; сверяйте тот же UUID.");
    }
    private static void RequireContext(CapabilityReply cap, RegisterLotContext pick)
    {
        if (pick.WarehouseId != cap.WarehouseId || pick.ProductId != cap.ProductId || pick.Date != OperationalDate(cap.WarehouseLocalDate))
            throw new InvalidDataException("Склад, товар или дата изменились. Выберите учебную партию снова.");
    }
    private static OrdinaryExpiryLot ToPreview(PreviewLot lot) => new()
    {
        LotId = lot.LotId, LotCode = lot.Code, ExpirationDate = lot.ExpirationDate, FreeQuantityMilli = lot.FreeQuantityMilli,
        Status = lot.ExpirationDate.Length == 0 ? StockLotExpiryStatus.Undated : lot.Expired ? StockLotExpiryStatus.Expired : StockLotExpiryStatus.DatedNotExpired
    };
    private static DateOnly OperationalDate(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : throw new InvalidDataException("Стенд вернул неверную календарную дату.");
    private static string Units(long milli) => (milli / 1000m).ToString("0.###", Russian);
    private static string Money(long kopecks) => (kopecks / 100m).ToString("0.00", Russian) + " ₽";
}
#endif
