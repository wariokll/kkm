using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class CashReturnWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly ReturnContext? _context;
    private readonly CashReceipt? _savedReturn;
    private readonly Dictionary<string, CashReturnQuantity> _selected = new(StringComparer.Ordinal);
    private CashReturnSource? _source;
    private RegisterReturnApproval? _approval;
    private CashApprovalIntent? _cashIntent;
    private CashReceipt? _egaisDraft;
    private CashReceipt? _resumingEgais;
    private Guid _operation = Guid.CreateVersion7();
    private bool _requestedApproval;
    private bool _saving;

    public CashReturnWindow() => InitializeComponent();

    internal CashReturnWindow(StockCache cache, RegisterSession session, IFiscalShiftDevice device, ICardTerminal terminal,
        CashReceipt? savedReturn, CashReceipt? pendingEgais) : this()
    {
        _context = new ReturnContext(cache, session, device, terminal);
        _savedReturn = savedReturn;
        if (pendingEgais is not null)
        {
            ShowPendingEgais(pendingEgais);
        }
        else if (savedReturn is not null)
        {
            FindReceiptPanel.IsVisible = ReturnQuantityPanel.IsVisible = false;
            ReturnLines.ItemsSource = savedReturn.Lines.Select(line =>
                new ReturnRow(null, $"{line.Product.Name} · {Number(line.QuantityMilli)} {line.Product.Unit}")).ToArray();
            ShowTotal(savedReturn.CashTotalKopecks, savedReturn.BonusPaymentKopecks, savedReturn.TerminalOperationId.HasValue);
            SaveReturn.Content = "Подтвердить возврат";
            SaveReturn.IsEnabled = true;
            ReturnMessage.Text = $"Исходный чек {savedReturn.OriginalReceiptId:N}.";
        }
        else if (cache.ReadCashApprovalIntent(session.Origin, session.User.Id) is { } intent)
        {
            ShowCashIntent(cache, session, intent);
        }
    }

    private void ShowCashIntent(StockCache cache, RegisterSession session, CashApprovalIntent intent)
    {
        _cashIntent = intent;
        var body = intent.Request.Receipt;
        _operation = Guid.Parse(body.ReceiptId);
        _source = cache.FindCashReturnSource(session.Origin, body.OriginalReceiptId);
        _selected.Clear();
        foreach (var line in body.Lines)
        {
            _selected.Add(line.ProductId, new CashReturnQuantity(line.ProductId, line.QuantityMilli));
        }
        FindReceiptPanel.IsVisible = ReturnQuantityPanel.IsVisible = ReturnMarksPanel.IsVisible = RemoveReturnSelection.IsVisible = false;
        ReturnLines.ItemsSource = body.Lines.Select(line => new ReturnRow(null,
            $"{_source?.Items.FirstOrDefault(x => x.Original.Product.Id == line.ProductId)?.Original.Product.Name ?? line.ProductId} · {Number(line.QuantityMilli)}")).ToArray();
        ShowTotal(body.TotalKopecks - body.BonusPaymentKopecks, body.BonusPaymentKopecks, false);
        SaveReturn.Content = "Продолжить согласование";
        SaveReturn.IsEnabled = _source is not null;
        ReturnMessage.Text = $"Сохранён возврат {body.ReceiptId} к чеку {body.OriginalReceiptId}. "
            + (_source is null ? "Исходный чек недоступен. Требуется сверка по номеру возврата."
                : $"Продолжите с менеджером {intent.ManagerLogin}. Новый возврат создавать не нужно.");
    }

    private async void OnOpenReceiptPad(object? sender, RoutedEventArgs args)
    {
        if (!_saving && await RegisterReceiptPadWindow.ShowAsync(this, OriginalReceipt.Text ?? "") is { } number)
        {
            OriginalReceipt.Text = number;
        }
    }

    private void OnOriginalReceiptKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && !_saving)
        {
            args.Handled = true;
            OnFindReceipt(sender, args);
        }
    }

    private void OnFindReceipt(object? sender, RoutedEventArgs args)
    {
        if (_context is not { } context)
        {
            return;
        }

        _selected.Clear();
        ResetApproval();
        try
        {
            _source = context.Cache.FindCashReturnSource(context.Session.Origin, OriginalReceipt.Text ?? "");
            ReturnMessage.Text = _source is null ? "Подтверждённый чек этой кассы не найден." : "";
        }
        catch (SqliteException)
        {
            _source = null;
            ReturnMessage.Text = "Не удалось прочитать журнал чеков.";
        }

        ShowLines();
    }

    private static bool CanEnterQuantity(CashReturnItem? item) =>
        item is { AvailableMilli: > 0, AvailableEgaisMarks: null, AvailableMarkingCodes: null };

    private void OnReturnLineChanged(object? sender, SelectionChangedEventArgs args)
    {
        var row = ReturnLines.SelectedItem as ReturnRow;
        var item = row?.Item;
        ReturnQuantity.IsEnabled = SetReturnQuantity.IsEnabled = CanEnterQuantity(item);
        RemoveReturnSelection.IsEnabled = item is not null && _selected.ContainsKey(item.Original.Product.Id);
        ReturnQuantity.Text = item is not null && _selected.TryGetValue(item.Original.Product.Id, out var selected)
            ? Number(selected.QuantityMilli) : "";
    }

    private void OnSetQuantity(object? sender, RoutedEventArgs args)
    {
        if (ReturnLines.SelectedItem is not ReturnRow { Item: { } item })
        {
            return;
        }

        var id = item.Original.Product.Id;
        try
        {
            var input = ReturnQuantity.Text?.Trim() ?? "";
            var quantity = input == "0" || input.Length == 0 ? 0 : StockWindow.ParseQuantity(input);
            if (quantity == 0)
            {
                _selected.Remove(id);
            }
            else
            {
                var selection = new CashReturnQuantity(id, quantity);
                _source!.Quote([selection]);
                _selected[id] = selection;
            }
            ResetApproval();
            ReturnMessage.Text = "";
            ShowLines(id);
        }
        catch (CashReturnException problem)
        {
            ReturnMessage.Text = StockWindow.DescribeCashReturn(problem);
        }
        catch (BasketException)
        {
            ReturnMessage.Text = "Проверьте количество товара.";
        }
    }

    private void OnSetAll(object? sender, RoutedEventArgs args)
    {
        if (_source is not { } source)
        {
            return;
        }

        foreach (var item in source.Items.Where(CanEnterQuantity))
        {
            _selected[item.Original.Product.Id] = new CashReturnQuantity(item.Original.Product.Id, item.AvailableMilli);
        }

        ResetApproval();
        ReturnMessage.Text = "";
        ShowLines();
    }

    private void OnReturnMarkKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            ScanReturnMark();
        }
    }

    private void OnAddReturnMark(object? sender, RoutedEventArgs args) => ScanReturnMark();

    private void ScanReturnMark()
    {
        var input = ReturnMark.Text ?? "";
        var scan = input.TrimEnd('\r', '\n');
        var marking = scan.StartsWith("]d2", StringComparison.Ordinal) ? scan[3..] : scan;
        var item = _source?.Items.FirstOrDefault(row => row.AvailableMarkingCodes?.Contains(marking, StringComparer.Ordinal) == true);
        var isMarked = item is not null;
        var code = isMarked ? marking : input.Trim();
        item ??= _source?.Items.FirstOrDefault(row => row.AvailableEgaisMarks?.Contains(code, StringComparer.Ordinal) == true);
        if (item is null)
        {
            ReturnMessage.Text = "Марка отсутствует среди доступных к возврату позиций этого чека.";
            ReturnMark.SelectAll();
            return;
        }
        var product = item.Original.Product.Id;
        var selected = _selected.GetValueOrDefault(product);
        var marks = (isMarked ? selected?.MarkingCodes : selected?.EgaisMarks) ?? [];
        if (marks.Contains(code, StringComparer.Ordinal))
        {
            ReturnMessage.Text = "Эта марка уже добавлена в возврат.";
            ReturnMark.SelectAll();
            return;
        }
        var selection = isMarked
            ? new CashReturnQuantity(product, (marks.Count + 1) * 1000L, MarkingCodes: [.. marks, code])
            : new CashReturnQuantity(product, (marks.Count + 1) * 1000L, EgaisMarks: [.. marks, code]);
        try
        {
            _source!.Quote([selection]);
        }
        catch (CashReturnException problem)
        {
            ReturnMessage.Text = StockWindow.DescribeCashReturn(problem);
            return;
        }
        _selected[product] = selection;
        ResetApproval();
        ReturnMessage.Text = "";
        ReturnMark.Clear();
        ShowLines(product);
        ReturnMark.Focus();
    }

    private void OnRemoveReturnSelection(object? sender, RoutedEventArgs args)
    {
        if (ReturnLines.SelectedItem is ReturnRow { Item.Original.Product.Id: var product } && _selected.Remove(product))
        {
            ResetApproval();
            ShowLines(product);
        }
    }

    private void OnCloseReturn(object? sender, RoutedEventArgs args) => Close(null);

    private async void OnSaveReturn(object? sender, RoutedEventArgs args)
    {
        if (_saving || _context is not { } context || (_savedReturn is null && _resumingEgais is null && (_source is null || _selected.Count == 0)))
        {
            return;
        }

        _saving = true;
        bool confirmed;
        try
        {
            confirmed = await TouchActionConfirmation.ShowAsync(this, "Оформить возврат?",
                $"{RefundTotal.Text}\nПроверьте выбранные позиции и сумму.", _resumingEgais is null ? "Оформить возврат" : "Продолжить возврат");
        }
        finally
        {
            _saving = false;
        }
        if (!confirmed) return;

        _saving = true;
        IsEnabled = false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        bool firstCashApprovalAttempt = false;
        try
        {
            var lines = _selected.Values.ToArray();
            if (_resumingEgais is { } pending)
            {
                if (context.Device is not IEgaisFiscalDevice device)
                {
                    ReturnMessage.Text = "Для продолжения возврата нужна совместимая ККТ.";
                    return;
                }
                var recovered = await Task.Run(() => context.Session.RecoverEgaisReturnAsync(context.Cache, device, context.Terminal,
                    submitTerminal: true, limit.Token, pending.Id));
                ShowEgaisOutcome(recovered);
                return;
            }
            if (_approval is null)
            {
                if (_source?.Receipt is { Marking: not null } original)
                {
                    if (original.TerminalOperationId.HasValue || context.Device is not IMarkingFiscalDevice)
                    {
                        ReturnMessage.Text = StockWindow.DescribeCashReturn(new CashReturnException(CashReturnError.MarkedRefundRequiresCash));
                        return;
                    }
                    if (lines.All(line => line.MarkingCodes is not { Count: > 0 }))
                    {
                        ReturnMessage.Text = StockWindow.DescribeCashReturn(new CashReturnException(CashReturnError.InvalidMarkingCodes));
                        return;
                    }
                }
                if (context.Session.IsOffline)
                {
                    ReturnMessage.Text = "Для подтверждения менеджером подключите кассу к серверу.";
                    return;
                }

                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                var registerId = await Task.Run(context.Cache.GetRegisterId);
                var connection = RegisterPinConnection.FromSettings(registerId, context.Session.Origin);
                using var manager = await new ManagerPinWindow(connection, context.Session.User.Id).ShowDialog<RegisterSession?>(this);
                if (manager is null)
                {
                    ReturnMessage.Text = "Возврат не подтверждён менеджером.";
                    return;
                }

                limit.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    if (lines.Any(line => line.EgaisMarks is { Count: > 0 }))
                    {
                        if (context.Device is not IEgaisFiscalDevice device)
                        {
                            ReturnMessage.Text = "Для возврата ЕГАИС нужна совместимая ККТ.";
                            return;
                        }
                        _egaisDraft ??= await Task.Run(() => context.Session.PrepareEgaisReturnAsync(context.Cache, _operation, _source!.Receipt.Id,
                            lines, device, limit.Token));
                    }

                    var approvedReceipt = _egaisDraft ?? _savedReturn;
                    var request = _cashIntent?.Request ?? (approvedReceipt is { } saved ? StockCache.ReturnApprovalRequest(saved)
                        : StockCache.ReturnApprovalRequest(_operation, _source!, context.Session.User.Id, lines));
                    if (approvedReceipt is null && _source?.Receipt is { TerminalOperationId: null, EgaisSale: null, Marking: null })
                    {
                        if (_cashIntent is { } pendingIntent && pendingIntent.ManagerId != manager.User.Id)
                        {
                            ReturnMessage.Text = $"Продолжите с менеджером {pendingIntent.ManagerLogin}. Номер возврата: {_operation}.";
                            return;
                        }
                        var intent = _cashIntent ?? new CashApprovalIntent(manager.User.Id, manager.User.Login, request);
                        firstCashApprovalAttempt = context.Cache.RememberCashApprovalIntent(context.Session.Origin, intent);
                        ShowCashIntent(context.Cache, context.Session, intent);
                    }
                    _requestedApproval = true;
                    _approval = await manager.ApproveReturnAsync(request, limit.Token);
                    if (request.Receipt.MarkingCodes.Count > 0)
                    {
                        _operation = Guid.Parse(_approval.Receipt.ReceiptId);
                    }
                }
                finally
                {
                    using var logout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await manager.SignOutPinAsync(logout.Token);
                    }
                    catch (Exception problem) when (problem is RpcException or OperationCanceledException)
                    {
                        // The temporary session is disposed even if the server is unreachable.
                    }
                }
            }

            var approval = _approval;
            if (_egaisDraft is { } draft && context.Device is IEgaisFiscalDevice egais)
            {
                var result = await Task.Run(() => context.Session.SaveEgaisReturnAsync(context.Cache, draft, approval, egais,
                    context.Terminal, limit.Token));
                ShowEgaisOutcome(result);
                return;
            }
            if (_savedReturn is null && _source!.Receipt.TerminalOperationId.HasValue)
            {
                var result = await Task.Run(() => context.Cache.RefundByCardAsync(_operation, _source.Receipt.Id, context.Session.Origin,
                    context.Session.User, lines, approval, context.Device, context.Terminal, limit.Token, context.Session));
                if (result.Receipt is { } refund)
                {
                    Close(refund);
                }
                else
                {
                    ResetApproval();
                    ReturnMessage.Text = "Терминал отклонил возврат. Проверьте исходную оплату и повторите с новым подтверждением.";
                }
                return;
            }

            var receipt = await Task.Run(async () =>
            {
                if (_savedReturn is { } saved)
                {
                    context.Cache.AttachCashReturnApproval(saved.Id, context.Session.Origin, context.Session.User.Id, approval, context.Session);
                    return saved;
                }

                return await context.Cache.SaveCashReturnAsync(_operation, _source!.Receipt.Id, context.Session.Origin,
                    context.Session.User, lines, approval, context.Device, limit.Token, context.Session);
            });
            Close(receipt);
        }
        catch (RpcException problem)
        {
            if (firstCashApprovalAttempt && _cashIntent is { } intent && problem.Trailers.GetValue("retail-cash-approval") == "not-issued")
            {
                context.Cache.ForgetRejectedCashApprovalIntent(context.Session.Origin, intent.Request);
                _cashIntent = null;
                ResetApproval();
                FindReceiptPanel.IsVisible = ReturnQuantityPanel.IsVisible = RemoveReturnSelection.IsVisible = true;
                SaveReturn.Content = "Подтвердить и оформить";
                _selected.Clear();
                ShowLines();
                ReturnMessage.Text = "Сервер отклонил возврат до фискализации. Проверьте сумму, количество и цены исходного чека.";
                return;
            }
            ReturnMessage.Text = _cashIntent is not null && problem.StatusCode is not StatusCode.Unauthenticated
                ? $"Согласование не завершено. Продолжите с тем же номером {_operation} и менеджером {_cashIntent.ManagerLogin}."
                : problem.StatusCode switch
            {
                StatusCode.Unauthenticated => "Сеанс менеджера завершён. Подтвердите возврат заново по PIN.",
                StatusCode.PermissionDenied => "Возврат подтверждает другой сотрудник с ролью менеджера.",
                StatusCode.FailedPrecondition or StatusCode.NotFound => "Сервер не подтвердил доступность возврата. Проверьте исходный чек и количество.",
                StatusCode.AlreadyExists => "Сервер уже обработал этот номер возврата. Обновите журнал.",
                _ => "Для подтверждения менеджером требуется связь с сервером."
            };
        }
        catch (InvalidDataException problem)
        {
            ReturnMessage.Text = problem.Message;
        }
        catch (CashReturnException problem)
        {
            ReturnMessage.Text = StockWindow.DescribeCashReturn(problem);
        }
        catch (FiscalShiftException problem)
        {
            ReturnMessage.Text = StockWindow.DescribeShiftError(problem);
        }
        catch (CashPaymentException problem)
        {
            if (problem.Error == CashPaymentError.EgaisDeviceBusy && context.Cache.FindPendingEgaisReturn(context.Session.Origin, context.Session.User.Id) is null)
            {
                ResetApproval();
            }
            ReturnMessage.Text = problem.Error == CashPaymentError.InvalidContext
                ? "Для возврата ЕГАИС требуется подключение кассы к серверу."
                : StockWindow.DescribeEgaisPayment(problem.Error);
        }
        catch (Exception problem) when (problem is SqliteException or IOException or OperationCanceledException)
        {
            ReturnMessage.Text = _source?.Receipt.TerminalOperationId is not null
                ? "Результат возврата неизвестен. Закройте окно и проверьте операцию терминала на кассе."
                : "Не удалось сохранить возврат. Повторите операцию с теми же данными.";
        }
        finally
        {
            try
            {
                if (_egaisDraft is not null || _resumingEgais is not null)
                {
                    UpdatePendingEgais(context);
                }
            }
            catch (SqliteException)
            {
                ReturnMessage.Text = "Не удалось проверить сохранённый возврат. Повторите проверку.";
            }
            IsEnabled = true;
            _saving = false;
        }
    }

    private void UpdatePendingEgais(ReturnContext context)
    {
        if (context.Cache.FindPendingEgaisReturn(context.Session.Origin, context.Session.User.Id) is { } pending)
        {
            ShowPendingEgais(pending);
        }
        else if (_resumingEgais is not null)
        {
            _resumingEgais = null;
            FindReceiptPanel.IsVisible = ReturnQuantityPanel.IsVisible = ManagerPanel.IsVisible = true;
            SaveReturn.Content = "Подтвердить и оформить";
            ResetApproval();
            ShowLines();
        }
    }

    private void ShowPendingEgais(CashReceipt pending)
    {
        _resumingEgais = pending;
        FindReceiptPanel.IsVisible = ReturnQuantityPanel.IsVisible = ReturnMarksPanel.IsVisible = ManagerPanel.IsVisible = false;
        ReturnLines.ItemsSource = pending.Lines.Select(line =>
            new ReturnRow(null, $"{line.Product.Name} · {Number(line.QuantityMilli)} {line.Product.Unit}")).ToArray();
        ShowTotal(pending.CashTotalKopecks, pending.BonusPaymentKopecks, pending.TerminalOperationId.HasValue);
        SaveReturn.Content = "Проверить и продолжить";
        SaveReturn.IsEnabled = true;
    }

    private void ShowEgaisOutcome(EgaisReturnOutcome? result)
    {
        if (result?.Receipt is { } saved)
        {
            Close(saved);
            return;
        }
        if (result?.Status == EgaisSaleChequeStatus.Rejected)
        {
            ResetApproval();
        }
        ReturnMessage.Text = StockWindow.DescribeEgaisReturn(result);
    }

    private void ShowLines(string? focus = null)
    {
        var rows = _source?.Items.Select(item =>
        {
            var product = item.Original.Product;
            var chosen = _selected.GetValueOrDefault(product.Id)?.QuantityMilli ?? 0;
            return new ReturnRow(item,
                $"{product.Name} · доступно {Number(item.AvailableMilli)} {product.Unit} · выбрано {Number(chosen)}");
        }).ToArray() ?? [];
        ReturnLines.ItemsSource = rows;
        ReturnLines.SelectedItem = rows.FirstOrDefault(row => row.Item?.Original.Product.Id == focus) ?? rows.FirstOrDefault();
        ReturnMarksPanel.IsVisible = rows.Any(row => row.Item?.AvailableEgaisMarks is { Count: > 0 }
            || row.Item?.AvailableMarkingCodes is { Count: > 0 });
        SetReturnAll.Content = ReturnMarksPanel.IsVisible ? "Весь остаток без марок" : "Весь остаток";
        SetReturnAll.IsEnabled = rows.Any(row => CanEnterQuantity(row.Item));
        SaveReturn.IsEnabled = _selected.Count != 0;
        var quote = _selected.Count == 0 ? [] : _source!.Quote(_selected.Values);
        var bonus = quote.Sum(line => line.BonusPaymentKopecks);
        ShowTotal(quote.Sum(line => line.TotalKopecks) - bonus, bonus, _source?.Receipt.TerminalOperationId is not null);
    }

    private void ResetApproval()
    {
        _egaisDraft = null;
        if (_requestedApproval)
        {
            _operation = Guid.CreateVersion7();
            _requestedApproval = false;
            _approval = null;
        }
    }

    private void ShowTotal(long cash, long bonus, bool card)
    {
        var amount = (cash / 100m).ToString("N2", Russian);
        RefundTotal.Text = card ? $"На банковскую карту {amount} ₽"
            : bonus == 0 ? $"К возврату {amount} ₽"
            : $"Наличными {amount} ₽   Бонусами {StockWindow.FormatBonus(bonus)}";
    }

    private static string Number(long milli) => (milli / 1000m).ToString("0.###", Russian);

    private sealed record ReturnRow(CashReturnItem? Item, string Text);
    private sealed record ReturnContext(StockCache Cache, RegisterSession Session, IFiscalShiftDevice Device, ICardTerminal Terminal);
}
