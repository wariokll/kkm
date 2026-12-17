using Avalonia.Controls;
using Avalonia.Interactivity;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

public sealed partial class RecoverableLotWriteOffWindow : Window
{
    private const string Unknown = "Результат не подтверждён. Сначала сверьте UUID; новый документ создавать нельзя.";
    private const string Conflict = "Сверка выявила конфликт. Запись сохранена; не создавайте новое списание взамен.";
    private readonly OfficeClient? client;
    private readonly LotWriteOffTarget? target;
    private readonly LotWriteOffRecoveryStore? storage;
    private readonly LotWriteOffBinding? binding;
    private readonly bool reopened;
    private LotWriteOffRequest? exact;
    private LotWriteOffRecoveryItem? pending;
    private bool busy;
    private bool retryAllowed;
    private bool localBlocked;
    internal LotWriteOffResult Result { get; private set; } = new(null,null);

    public RecoverableLotWriteOffWindow()
    {
        InitializeComponent();
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        UpdateControls();
    }

    internal RecoverableLotWriteOffWindow(OfficeClient client,LotWriteOffTarget target,LotWriteOffRecoveryStore storage,
        LotWriteOffRecoveryItem? pending,LotWriteOffBinding? binding) : this()
    {
        this.client = client;
        this.target = target;
        this.storage = storage;
        this.binding = binding;
        this.pending = pending;
        reopened = pending is not null;
        if (pending is not null)
        {
            var (_,request) = pending.Decode();
            exact = new(target,request.DocumentId,request.Lines[0].QuantityMilli,request.Reason);
            Result = new(exact,null);
        }
        var sku = target.Barcode.Length == 0 ? target.ProductId : target.Barcode;
        TargetInfo.Text = pending is null
            ? $"Склад: {target.Warehouse}\n{target.Product} · {sku}\nПартия №{target.LotId} · срок: {target.ExpiryLabel}\nУчётный остаток: {target.Quantity(target.BookQuantityMilli)}"
            : $"Склад: {target.Warehouse}\nТовар: {target.ProductId}\nПартия №{target.LotId}";
        QuantityLabel.Text += target.QuantityDecimals == 0 ? " (целое)" : $" (до {target.QuantityDecimals} знаков после запятой)";
        if (pending is not null) LotWriteOffStatus.Text = Unknown;
        else if (target.Regulated)
            LotWriteOffStatus.Text = "Обычное списание недоступно: нужна специализированная операция для маркировки или ЕГАИС.";
        UpdateControls();
    }

    private void UpdateControls()
    {
        LotWriteOffInput.IsVisible = exact is null && target is { Regulated: false } && !localBlocked;
        LotWriteOffSnapshot.IsVisible = exact is not null;
        CloseLotWriteOff.IsEnabled = !busy;
        CloseLotWriteOff.Content = pending is null ? "Закрыть" : "Отложить";
        ReviewLotWriteOff.IsVisible = exact is null && target is { Regulated: false } && !localBlocked;
        EditLotWriteOff.IsVisible = exact is not null && pending is null && !localBlocked;
        EditLotWriteOff.IsEnabled = !busy;
        CheckLotWriteOff.IsVisible = pending is not null;
        CheckLotWriteOff.IsEnabled = !busy;
        PostLotWriteOff.IsVisible = exact is not null && !localBlocked && (pending is null || retryAllowed);
        PostLotWriteOff.IsEnabled = !busy;
        PostLotWriteOff.Content = pending is null ? "Подтвердить списание" : "Повторить тот же запрос";
        if (exact is { } reviewed)
        {
            SnapshotInfo.Text = $"Списать: {reviewed.Target.Quantity(reviewed.QuantityMilli)}\nПричина: {reviewed.Reason}";
            LotWriteOffId.Text = reviewed.Id;
        }
    }

    private void CloseForm(object? sender,RoutedEventArgs args) { if (!busy) Close(); }

    private void EditForm(object? sender,RoutedEventArgs args)
    {
        if (busy || pending is not null || localBlocked) return;
        exact = null;
        LotWriteOffStatus.Text = "";
        UpdateControls();
    }

    private void ReviewForm(object? sender,RoutedEventArgs args)
    {
        if (busy || localBlocked || exact is not null || client is not { Rights.Clerk: true } || target is null) return;
        try
        {
            exact = target.Prepare(LotWriteOffQuantity.Text ?? "",LotWriteOffReason.Text ?? "");
            LotWriteOffStatus.Text = "Документ ещё не отправлен. Сверьте склад, товар, номер партии, количество и причину.";
            UpdateControls();
        }
        catch (FormatException error) { LotWriteOffStatus.Text = error.Message; }
    }

    private async void SendExactRequest(object? sender,RoutedEventArgs args)
    {
        if (busy || localBlocked || pending is not null && !retryAllowed || exact is not { } reviewed
            || client is not { Rights.Clerk: true } || storage is null) return;
        busy = true;
        retryAllowed = false;
        UpdateControls();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var repeat = pending is not null;
        var done = false;
        try
        {
            var call = client.Call.WithCancellationToken(limit.Token);
            if (pending is null)
            {
                LotWriteOffStatus.Text = "Проверяем защищённое восстановление…";
                var item = await client.PrepareRecovery(reviewed,binding!,call);
                try { storage.Save(item); }
                catch (Exception error) when (LocalError(error))
                {
                    // A partially durable local change may exist; do not send or make another request.
                    localBlocked = true;
                    LotWriteOffStatus.Text = "Защищённая запись не подтверждена. Списание не отправлялось; проверьте хранилище.";
                    return;
                }
                pending = item;
                Result = new(reviewed,null);
            }
            LotWriteOffStatus.Text = "Отправляем списание…";
            var result = await client.SendRecovery(pending,call);
            if (result.Outcome == LotWriteOffRecoveryOutcome.RejectedWithoutCommit)
            {
                if (repeat)
                {
                    LotWriteOffStatus.Text = "Сервер отклонил точный повтор. Сначала сверьте UUID; новый документ заблокирован.";
                    return;
                }
                // A definite rollback reply on our initial fresh request, not the absence of a UUID.
                storage.Clear(pending);
                pending = null;
                exact = null;
                Result = new(null,null);
                LotWriteOffStatus.Text = "Сервер отклонил списание без проведения. Проверьте доступный остаток и ограничения партии. Введённые данные сохранены.";
                return;
            }
            // Even a positive reply does not remove quarantine without an independent read-only check.
            var checkedResult = await client.ReconcileRecovery(pending,call);
            if (checkedResult.Outcome is LotWriteOffRecoveryOutcome.Posted or LotWriteOffRecoveryOutcome.Reversed)
            {
                Complete(checkedResult,repeat || result.Duplicate);
                done = true;
            }
            else LotWriteOffStatus.Text = checkedResult.Outcome == LotWriteOffRecoveryOutcome.Conflict ? Conflict : Unknown;
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists && pending is not null)
        {
            LotWriteOffStatus.Text = Conflict;
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException || LocalError(error))
        {
            LotWriteOffStatus.Text = pending is not null ? Unknown
                : "Сервер не подтвердил защищённое восстановление. Списание не отправлялось.";
        }
        finally { busy = false; UpdateControls(); }
        if (done) Close();
    }

    private async void CheckDocument(object? sender,RoutedEventArgs args)
    {
        if (busy || pending is not { } item || client is null || storage is null) return;
        busy = true;
        retryAllowed = false;
        UpdateControls();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var done = false;
        try
        {
            var found = await client.ReconcileRecovery(item,client.Call.WithCancellationToken(limit.Token));
            switch (found.Outcome)
            {
                case LotWriteOffRecoveryOutcome.Posted:
                case LotWriteOffRecoveryOutcome.Reversed:
                    Complete(found,duplicate:true);
                    done = true;
                    break;
                case LotWriteOffRecoveryOutcome.Missing:
                    retryAllowed = !reopened && !localBlocked && found.MayRetryExactRequest
                        && item.Decode().Envelope.UninterruptedInstance == found.UninterruptedInstance;
                    LotWriteOffStatus.Text = retryAllowed
                        ? "UUID пока не найден. Это не отмена. Если нужно, отдельно нажмите «Повторить тот же запрос»."
                        : "UUID не найден, но сервер не разрешает повтор. Новое списание заблокировано; обратитесь к администратору.";
                    break;
                default:
                    LotWriteOffStatus.Text = Conflict;
                    break;
            }
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException || LocalError(error))
        {
            LotWriteOffStatus.Text = "Не удалось безопасно сверить UUID. Запись сохранена; больше ничего не отправлено.";
        }
        finally { busy = false; UpdateControls(); }
        if (done) Close();
    }

    private void Complete(LotWriteOffRecoveryReply result,bool duplicate)
    {
        storage!.Clear(pending!);
        pending = null;
        Result = new(null,new DocumentReply { DocumentId = result.DocumentId,Duplicate = duplicate },
            Reversed:result.Outcome == LotWriteOffRecoveryOutcome.Reversed);
    }

    private static bool LocalError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or EntryPointNotFoundException;
}
