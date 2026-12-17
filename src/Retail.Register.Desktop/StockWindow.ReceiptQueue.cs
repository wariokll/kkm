using Avalonia.Interactivity;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private CancellationTokenSource? _receiptQueueRead;
    private Task _receiptQueueReads = Task.CompletedTask;
    private long _receiptQueueAfter;
    private long? _receiptQueueNext;

    private void OnReceiptQueueFirst(object? sender, RoutedEventArgs args) => StartReceiptQueueRead(0);
    private void OnReceiptQueueReload(object? sender, RoutedEventArgs args) => StartReceiptQueueRead(_receiptQueueAfter);

    private void OnReceiptQueueNext(object? sender, RoutedEventArgs args)
    {
        if (_receiptQueueNext is { } next) StartReceiptQueueRead(next);
    }

    private bool ViewingReceiptQueue => !_lifetime.IsCancellationRequested && RegisterReceiptQueueTab is not null &&
        ReferenceEquals(RegisterTabs?.SelectedItem, RegisterReceiptQueueTab);

    private void UpdateVisibleReceiptQueue()
    {
        // Existing refresh may change the queue. Reread SQLite only; never signal or join any sync/fiscal workflow.
        if (ViewingReceiptQueue)
            StartReceiptQueueRead(_receiptQueueAfter);
    }

    private void StartReceiptQueueRead(long after)
    {
        var read = LoadReceiptQueueAsync(after);
        // Cancelling a superseded read clears the UI immediately, but SQLite may
        // still be inside a synchronous call and hold the file open until disposal.
        _receiptQueueReads = _receiptQueueReads.IsCompleted ? read : Task.WhenAll(_receiptQueueReads, read);
    }

    internal Task WaitForReceiptQueueIdleAsync() => _receiptQueueReads;

    private static bool CanReadReceiptQueue(RegisterSession? session) =>
        session is not null && session.User.Roles.Contains("cashier") &&
        (!session.IsOffline || session.CanWorkOffline);

    private void ResetReceiptQueueView()
    {
        var previous = _receiptQueueRead;
        _receiptQueueRead = null;
        previous?.Cancel();
        _receiptQueueAfter = 0;
        _receiptQueueNext = null;
        if (ReceiptQueueItems is null) return;
        ReceiptQueueItems.ItemsSource = null;
        ReceiptQueueFirst.IsEnabled = ReceiptQueueReload.IsEnabled = ReceiptQueueNext.IsEnabled = false;
        ReceiptQueueOther.Text = ReceiptQueueStatus.Text = "";
    }

    private async Task LoadReceiptQueueAsync(long after)
    {
        ResetReceiptQueueView();
        if (!ViewingReceiptQueue || _cache is not { } cache)
            return;
        var session = _session;
        if (!CanReadReceiptQueue(session) || session is null)
        {
            ReceiptQueueStatus.Text = "Очередь доступна только в действующем сеансе кассира.";
            return;
        }

        _receiptQueueAfter = after;
        var ownUser = session.User.Clone();
        var origin = session.Origin;
        using var operation = TimedOperation(seconds: 3);
        _receiptQueueRead = operation;
        ReceiptQueueStatus.Text = "Читаю локальную очередь…";
        try
        {
            var page = await Task.Run(() => cache.ReadReceiptQueuePage(origin, ownUser, after, operation.Token), operation.Token);
            if (!SameQueueRequest())
                return;

            _receiptQueueNext = page.Next;
            ReceiptQueueOther.Text = page.OtherRejectedIsLowerBound
                ? page.OtherRejectedCount == 0 ? "Сводка ошибок других кассиров ограничена."
                    : $"Проблемных чеков других кассиров: не менее {page.OtherRejectedCount}."
                : $"Проблемных чеков других кассиров: {page.OtherRejectedCount}.";
            ReceiptQueueStatus.Text = page.OwnReceipts.Count == 0
                ? page.Next.HasValue ? "На этой странице нет чеков. Можно посмотреть дальше."
                    : after == 0 ? "Ваших чеков в очереди нет." : "Дальше чеков нет. Можно вернуться в начало."
                : $"Мои чеки на странице: {page.OwnReceipts.Count}. Не создавайте чек повторно.";
            ReceiptQueueItems.ItemsSource = page.OwnReceipts.Select(ReceiptQueueDisplayRow.Format).ToArray();
            ReceiptQueueScroll.Offset = default;
        }
        catch (Exception problem) when (IsOperationError(problem) || problem is InvalidOperationException)
        {
            if (SameQueueRequest())
                ReceiptQueueStatus.Text = "Не удалось прочитать локальную очередь. Перечитайте список.";
        }
        finally
        {
            if (ReferenceEquals(_receiptQueueRead, operation))
            {
                if (SameQueueRequest())
                {
                    _receiptQueueRead = null;
                    ReceiptQueueFirst.IsEnabled = after != 0;
                    ReceiptQueueReload.IsEnabled = true;
                    ReceiptQueueNext.IsEnabled = _receiptQueueNext.HasValue;
                }
                else
                {
                    ResetReceiptQueueView();
                }
            }
        }

        bool SameQueueRequest() => ReferenceEquals(_receiptQueueRead, operation) && ViewingReceiptQueue &&
            ReferenceEquals(_session, session) && CanReadReceiptQueue(_session) &&
            session.User.Id == ownUser.Id && session.Origin == origin;
    }

    private sealed record ReceiptQueueDisplayRow(string Title, string Identity, string Advice)
    {
        internal static ReceiptQueueDisplayRow Format(QueuedReceiptSummary item)
        {
            var kind = item.Kind == QueuedReceiptKind.Return ? "Возврат" : "Продажа";
            var stage = item.Stage switch
            {
                QueuedReceiptStage.AwaitingFiscalConfirmation => "ждёт подтверждения ККТ",
                QueuedReceiptStage.AwaitingServer => "ждёт отправки",
                _ => "требует сверки"
            };
            var time = item.CreatedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss zzz", Russian) ?? "время не записано";
            var advice = item.Reason switch
            {
                QueuedReceiptReason.FiscalConfirmationMissing =>
                    "Проверьте состояние ККТ. Если результат неясен, сообщите ответственному и не оплачивайте повторно.",
                QueuedReceiptReason.None =>
                    "Касса отправит чек штатно при работе с сервером. Если очередь не меняется, сообщите ответственному.",
                QueuedReceiptReason.IntegrityCheckFailed =>
                    "Не прошла проверка целостности. Передайте UUID чека ответственному.",
                QueuedReceiptReason.AccessDenied =>
                    "Сервер отклонил права. Передайте UUID чека ответственному для проверки полномочий.",
                QueuedReceiptReason.DataRejected =>
                    "Чек не принят по данным или условиям проведения. Передайте UUID ответственному для сверки.",
                QueuedReceiptReason.Conflict =>
                    "Сервер обнаружил конфликт. Попросите ответственного сверить UUID с журналом.",
                QueuedReceiptReason.SourceMissing =>
                    "Сервер не нашёл связанные данные. Попросите ответственного сверить UUID с журналом.",
                _ => "Чек не принят. Передайте UUID чека ответственному."
            };
            return new ReceiptQueueDisplayRow($"{kind} · {stage}", $"{item.ReceiptId:D} · {time}", advice);
        }
    }
}
