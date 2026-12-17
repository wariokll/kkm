using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

internal sealed class RegisterLotPreviewWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly RegisterLotContext context;
    private readonly Func<long, CancellationToken, Task<ListOrdinaryExpiryLotsReply>> list;
    private readonly Func<string, CancellationToken, Task<ResolveOrdinaryExpiryLotReply>> resolve;
    private readonly Func<OrdinaryExpiryLot, RegisterLotPricePreview?>? pricePreview;
    private readonly Button apply;
    private readonly Button query;
    private readonly TextBox code = Identify(new TextBox { MaxLength = 100, PlaceholderText = "Внутренний код LOT1…" }, "LotCode");
    private readonly ListBox rows = Identify(new ListBox { Classes = { "registerRows" } }, "LotCandidates");
    private readonly TextBlock status = Identify(new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap }, "LotStatus");
    private readonly TextBlock detail = Identify(new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap }, "LotDetail");
    private CancellationTokenSource? active;
    private OrdinaryExpiryLot? selected;
    private long after;
    private bool closed;
    private bool IsScan => context.Mode == LotExpiryInteractionMode.InternalLotCode;

    internal RegisterLotPreviewWindow(RegisterLotContext context, string product, string warehouse, string unit,
        Func<long, CancellationToken, Task<ListOrdinaryExpiryLotsReply>> list,
        Func<string, CancellationToken, Task<ResolveOrdinaryExpiryLotReply>> resolve,
        Func<OrdinaryExpiryLot, RegisterLotPricePreview?>? pricePreview = null)
    {
        if (context.Mode is not (LotExpiryInteractionMode.InternalLotCode or LotExpiryInteractionMode.ManualSelection))
            throw new ArgumentOutOfRangeException(nameof(context));
        (this.context, this.list, this.resolve, this.pricePreview) = (context, list, resolve, pricePreview);
        Title = "Сведения о партии";
        Width = 590; Height = 470; MinWidth = 390; MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        code.IsVisible = IsScan;
        AutomationProperties.SetName(code, "Внутренний код партии для сканера");
        query = Button(IsScan ? "Проверить код" : "Загрузить партии", "LotQuery", async () => await LoadAsync());
        apply = Button("Выбрать для проверки", "LotApply", () =>
        {
            if (!closed && active is null && selected is { } item && item.FreeQuantityMilli >= context.QuantityMilli)
                Close(new RegisterLotSelection(context, item.LotId, item.LotCode, pricePreview?.Invoke(item)));
            return Task.CompletedTask;
        });
        apply.IsEnabled = false;
        apply.Classes.Add("primary");
        code.TextChanged += (_, _) => { Invalidate(); status.Text = "Отсканируйте внутренний код партии, не штрихкод товара."; };
        code.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            await LoadAsync();
        };
        rows.SelectionChanged += (_, _) => SetSelection((rows.SelectedItem as Candidate)?.Lot);
        rows.IsVisible = !IsScan;
        status.Text = IsScan ? "Отсканируйте внутренний код партии, не штрихкод товара." : "Загрузите партии выбранного товара.";
        var header = new StackPanel { Spacing = 4, Children =
        {
            new TextBlock { Text = IsScan ? "Код партии" : "Выбор партии", Classes = { "screenTitle" } },
            new TextBlock { Text = $"{warehouse} · {product} · {Quantity(context.QuantityMilli)} {unit}", TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxLines = 2 },
            new TextBlock { Text = $"Сроки сравниваются с {context.Date:dd.MM.yyyy}. Только просмотр: не проверяет упаковку, не резервирует товар и не разрешает оплату.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "detail" } }, code
        }};
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children =
        {
            Button("Закрыть", "LotClose", () => { Close(); return Task.CompletedTask; }), query, apply
        }};
        var display = new StackPanel { Spacing = 5, Children = { status, detail } };
        Grid.SetRow(rows, 1); Grid.SetRow(display, 2); Grid.SetRow(footer, 3);
        Content = new Border { Classes = { "registerShell" }, Margin = new Thickness(8), Padding = new Thickness(12), Child =
            new Grid { RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 7, Children = { header, rows, display, footer } } };
        Opened += (_, _) => { if (IsScan) code.Focus(); };
        Closed += (_, _) => { closed = true; Invalidate(); };
    }

    private sealed record Candidate(OrdinaryExpiryLot Lot, string Label) { public override string ToString() => Label; }
    private static T Identify<T>(T control, string name) where T : Control { AutomationProperties.SetAutomationId(control, name); return control; }
    private static Button Button(string label, string name, Func<Task> click)
    {
        var button = Identify(new Button { Content = label, MinHeight = 48, Margin = new Thickness(5, 4, 0, 0) }, name);
        button.Click += async (_, _) => await click();
        return button;
    }

    private void Invalidate()
    {
        var previous = active; active = null; previous?.Cancel();
        SetSelection(null);
        query.IsEnabled = !closed;
    }

    private async Task LoadAsync()
    {
        if (closed || active is not null) return;
        SetSelection(null);
        var value = code.Text ?? "";
        if (IsScan && !RegisterLotPreview.TryCode(value, out _))
        {
            status.Text = "Нужен внутренний код LOT1, не EAN и не номер партии.";
            code.SelectAll();
            return;
        }
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        active = request;
        query.IsEnabled = false;
        status.Text = "Запрашиваем сведения о партиях…";
        bool IsCurrent() => !closed && ReferenceEquals(active, request);
        try
        {
            if (IsScan)
            {
                var reply = await resolve(value, request.Token);
                if (!IsCurrent()) return;
                Validate(reply.OperationalDate, reply.Lot);
                if (reply.Lot.LotCode != value) throw new InvalidDataException();
                active = null;
                status.Text = "Код относится к выбранному товару и складу по учёту.";
                SetSelection(reply.Lot);
                code.SelectAll();
            }
            else
            {
                var reply = await list(after, request.Token);
                if (!IsCurrent()) return;
                if (reply.OperationalDate != context.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    throw new InvalidDataException();
                var previous = after;
                foreach (var item in reply.Lots)
                {
                    Validate(reply.OperationalDate, item);
                    if (item.LotId <= previous) throw new InvalidDataException();
                    previous = item.LotId;
                }
                if (reply.HasMore && (reply.NextAfterLotId != previous || previous <= after)) throw new InvalidDataException();
                active = null;
                rows.ItemsSource = reply.Lots.Select(item => new Candidate(item, Label(item))).ToArray();
                after = reply.HasMore ? reply.NextAfterLotId : 0;
                query.Content = reply.HasMore ? "Следующие партии" : "К началу списка";
                status.Text = reply.Lots.Count == 0 ? "Нет свободных партий для этого товара." : "Выберите одну из партий.";
            }
        }
        catch (RpcException error)
        {
            if (!IsCurrent()) return;
            if (!IsScan) rows.ItemsSource = null;
            status.Text = error.StatusCode switch
            {
                StatusCode.InvalidArgument => "Недопустимый внутренний код или параметры запроса.",
                StatusCode.NotFound => "Код не найден для выбранного склада и товара или у партии нет свободного остатка.",
                StatusCode.FailedPrecondition => "Для этого товара обычный подбор партий недоступен. Используйте его штатный процесс.",
                StatusCode.Unimplemented => "На сервере нет просмотра партий в этом режиме.",
                StatusCode.PermissionDenied or StatusCode.Unauthenticated => "Сервер не подтвердил доступ к просмотру партий.",
                _ => "Нет ответа от сервера. Попробуйте ещё раз."
            };
        }
        catch (Exception error) when (error is InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            if (!IsCurrent()) return;
            if (!IsScan) rows.ItemsSource = null;
            status.Text = "Не удалось подтвердить ответ сервера. Повторите запрос.";
        }
        finally
        {
            if (ReferenceEquals(active, request)) active = null;
            if (!closed && active is null) query.IsEnabled = true;
        }
    }

    private void Validate(string date, OrdinaryExpiryLot? item)
    {
        if (date != context.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) || item is null || item.FreeQuantityMilli <= 0
            || !RegisterLotPreview.TryCode(item.LotCode, out var id) || id != item.LotId
            || item.Status is not (StockLotExpiryStatus.DatedNotExpired or StockLotExpiryStatus.Expired or StockLotExpiryStatus.Undated)
            || (item.Status == StockLotExpiryStatus.Undated ? item.ExpirationDate.Length != 0
                : !DateOnly.TryParseExact(item.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
                || (end < context.Date) != (item.Status == StockLotExpiryStatus.Expired))) throw new InvalidDataException();
    }

    private void SetSelection(OrdinaryExpiryLot? item)
    {
        selected = active is null ? item : null;
        apply.IsEnabled = selected is not null && selected.FreeQuantityMilli >= context.QuantityMilli;
        detail.Text = selected is null ? "" : Label(selected) + (apply.IsEnabled ? "" : " · меньше нужного количества");
        if (selected is not null && pricePreview is not null)
            detail.Text += pricePreview(selected) is { } preview ? "\nСправочно с НДС: " + preview.Describe() : "\nЦена не подтверждена.";
    }

    private static string Quantity(long value) => (value / 1000m).ToString("0.###", Russian);
    private static string Label(OrdinaryExpiryLot item) => $"№{item.LotId} · {item.Status switch
    {
        StockLotExpiryStatus.Expired => $"просрочено ({item.ExpirationDate})",
        StockLotExpiryStatus.DatedNotExpired => $"срок {item.ExpirationDate}",
        _ => "без даты"
    }} · свободно {Quantity(item.FreeQuantityMilli)}";
}
