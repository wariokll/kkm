using Avalonia.Controls;
using Avalonia.Interactivity;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

public sealed partial class LotWriteOffWindow : Window
{
    private const string Unknown = "Результат не подтверждён. Сверьте UUID или повторите только этот же запрос. Не создавайте новое списание взамен.";
    private const string Conflict = "Сервер отклонил повтор по этому UUID: конфликт реквизитов. Сверьте журнал; не создавайте новый документ взамен.";
    private readonly OfficeClient? client;
    private readonly LotWriteOffTarget? target;
    private LotWriteOffRequest? exact;
    private bool uncertain;
    private bool busy;
    private bool conflictingId;
    internal LotWriteOffResult Result { get; private set; } = new(null, null);

    public LotWriteOffWindow()
    {
        InitializeComponent();
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        UpdateControls();
    }

    internal LotWriteOffWindow(OfficeClient client, LotWriteOffTarget target, LotWriteOffResult? pending) : this()
    {
        this.client = client;
        this.target = target;
        exact = pending?.Pending;
        uncertain = exact is not null;
        conflictingId = pending?.Conflict ?? false;
        Result = pending ?? new(null, null);
        var sku = target.Barcode.Length == 0 ? target.ProductId : target.Barcode;
        TargetInfo.Text = $"Склад: {target.Warehouse}\n{target.Product} · {sku}\nПартия №{target.LotId} · срок: {target.ExpiryLabel}\nУчётный остаток: {target.Quantity(target.BookQuantityMilli)}";
        QuantityLabel.Text += target.QuantityDecimals == 0 ? " (целое)" : $" (до {target.QuantityDecimals} знаков после запятой)";
        if (uncertain) LotWriteOffStatus.Text = conflictingId ? Conflict : Unknown;
        else if (target.Regulated)
            LotWriteOffStatus.Text = "Обычное списание недоступно: нужна специализированная операция для маркировки или ЕГАИС.";
        UpdateControls();
    }

    private void UpdateControls()
    {
        LotWriteOffInput.IsVisible = exact is null && target is { Regulated: false };
        LotWriteOffSnapshot.IsVisible = exact is not null;
        CloseLotWriteOff.IsEnabled = !busy;
        CloseLotWriteOff.Content = uncertain ? "Отложить" : "Закрыть";
        ReviewLotWriteOff.IsVisible = exact is null && target is { Regulated: false };
        EditLotWriteOff.IsVisible = exact is not null && !uncertain;
        EditLotWriteOff.IsEnabled = !busy;
        CheckLotWriteOff.IsVisible = uncertain;
        CheckLotWriteOff.IsEnabled = !busy;
        PostLotWriteOff.IsVisible = exact is not null && !conflictingId;
        PostLotWriteOff.IsEnabled = !busy;
        PostLotWriteOff.Content = uncertain ? "Повторить тот же запрос" : "Подтвердить списание";
        if (exact is { } reviewed)
        {
            SnapshotInfo.Text = $"Списать: {reviewed.Target.Quantity(reviewed.QuantityMilli)}\nПричина: {reviewed.Reason}";
            LotWriteOffId.Text = reviewed.Id;
        }
    }

    private void CloseForm(object? sender, RoutedEventArgs args)
    {
        if (!busy) Close();
    }

    private void EditForm(object? sender, RoutedEventArgs args)
    {
        if (busy || uncertain) return;
        exact = null;
        LotWriteOffStatus.Text = "";
        UpdateControls();
    }

    private void ReviewForm(object? sender, RoutedEventArgs args)
    {
        if (busy || exact is not null || client is not { Rights.Clerk: true } || target is null) return;
        try
        {
            exact = target.Prepare(LotWriteOffQuantity.Text ?? "", LotWriteOffReason.Text ?? "");
            LotWriteOffStatus.Text = "Документ ещё не отправлен. Сверьте склад, товар, номер партии, количество и причину.";
            UpdateControls();
        }
        catch (FormatException error) { LotWriteOffStatus.Text = error.Message; }
    }

    private async void SendExactRequest(object? sender, RoutedEventArgs args)
    {
        if (busy || conflictingId || exact is not { } reviewed || client is not { Rights.Clerk: true }) return;
        busy = true;
        UpdateControls();
        LotWriteOffStatus.Text = "Отправляем списание…";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var attempted = false;
        DocumentReply? accepted = null;
        try
        {
            var call = client.Call.WithCancellationToken(limit.Token);
            await client.CheckSessionAsync(call);
            attempted = true;
            var reply = await client.StockApi.PostWriteOffAsync(reviewed.ToProto(), call);
            if (reply.DocumentId != reviewed.Id) MarkUncertain(reviewed);
            else accepted = reply;
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists && attempted)
        {
            MarkUncertain(reviewed);
            conflictingId = true;
            Result = Result with { Conflict = true };
            LotWriteOffStatus.Text = Conflict;
        }
        catch (RpcException error) when (!uncertain && (!attempted || IsDefiniteRejection(error.StatusCode)))
        {
            exact = null;
            LotWriteOffStatus.Text = error.StatusCode switch
            {
                StatusCode.PermissionDenied or StatusCode.Unauthenticated => "Нет доступа к списанию. Проверьте права и войдите заново.",
                StatusCode.FailedPrecondition or StatusCode.Aborted => "Сервер отклонил списание. Проверьте доступный остаток и ограничения партии. Введённые данные сохранены.",
                StatusCode.InvalidArgument or StatusCode.NotFound => "Сервер отклонил реквизиты. Сверьте товар, партию и количество. Введённые данные сохранены.",
                _ => "Сеанс не подтверждён; запрос списания не отправлялся. Повторите проверку."
            };
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException)
        {
            if (attempted || uncertain) MarkUncertain(reviewed);
            else LotWriteOffStatus.Text = "Сеанс не подтверждён; запрос списания не отправлялся.";
        }
        finally
        {
            busy = false;
            UpdateControls();
        }
        if (accepted is { } replyAccepted)
        {
            Result = new(null, replyAccepted);
            Close();
        }
    }

    private void MarkUncertain(LotWriteOffRequest reviewed)
    {
        uncertain = true;
        Result = new(reviewed, null);
        LotWriteOffStatus.Text = Unknown;
    }

    private async void CheckDocument(object? sender, RoutedEventArgs args)
    {
        if (busy || !uncertain || exact is not { } reviewed || client is null) return;
        busy = true;
        UpdateControls();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var call = client.Call.WithCancellationToken(limit.Token);
            await client.CheckSessionAsync(call);
            var found = await client.StockApi.GetDocumentAsync(new() { DocumentId = reviewed.Id }, call);
            if (found.Id != reviewed.Id || found.Kind != InventoryDocumentKind.WriteOff)
            {
                conflictingId = true;
                Result = Result with { Conflict = true };
                LotWriteOffStatus.Text = "По UUID найден документ другого типа. Не повторяйте списание до сверки.";
                return;
            }
            LotWriteOffStatus.Text = found.Status switch
                {
                    InventoryDocumentStatus.Posted => "В журнале по UUID: списание проведено. Точный повтор сверит реквизиты, не создавая нового движения.",
                    InventoryDocumentStatus.Reversed => "В журнале по UUID: списание сторнировано. Не создавайте новое списание без проверки.",
                    _ => "По этому UUID найден документ с неизвестным статусом. Проверьте журнал."
                };
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.NotFound)
        {
            LotWriteOffStatus.Text = "UUID пока не найден. Это не отмена предыдущей отправки. Повторяйте только тот же запрос.";
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException)
        {
            LotWriteOffStatus.Text = "Не удалось сверить UUID. Сохраните номер документа; не создавайте новый взамен.";
        }
        finally { busy = false; UpdateControls(); }
    }

    private static bool IsDefiniteRejection(StatusCode status) => status is StatusCode.PermissionDenied
        or StatusCode.Unauthenticated or StatusCode.Aborted or StatusCode.InvalidArgument or StatusCode.NotFound
        or StatusCode.FailedPrecondition or StatusCode.Unimplemented;
}
