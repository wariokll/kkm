using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow : Window
{
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Func<string, OfficeClient> createClient;
    private OfficeClient? session;
    private OfficeClient Api => session ?? throw new FormatException("Выполните вход.");
    private CancellationTokenSource? active;
    private Draft? draft;
    private bool readyToClose;
    private string Location => (Warehouse.SelectedItem as Choice<string>)?.Value ?? throw new FormatException("Выберите склад.");
    private Operation ActionKind => (Operation)Kind.SelectedIndex;

    public OfficeWindow() : this(server => new OfficeClient(server), recoveryDirectory: Environment.GetEnvironmentVariable(LotWriteOffRecoveryStore.Setting)) { }

    internal OfficeWindow(Func<string, OfficeClient> createClient,Func<string,Task<LotLabelDestination?>>? pickLotLabel = null,
        string? recoveryDirectory = null)
    {
        this.createClient = createClient;
        this.recoveryDirectory = recoveryDirectory;
        this.pickLotLabel = pickLotLabel ?? PickLotLabelAsync;
        InitializeComponent();
        Lots.SelectionChanged += (_, _) => UpdateLotWriteOffAction();
        ExpiryDate.SelectedDateChanged += (_, _) => UpdateLotLabelAction();
        Kind.ItemsSource = new[] { "Поступление", "Инвентаризация", "Списание", "Переоценка и уценка" };
        Kind.SelectionChanged += (_, _) => FormChanged();
        Kind.SelectedIndex = 0;
        Warehouse.SelectionChanged += (_, _) => ClearWarehouse();
        Supplier.SelectionChanged += (_, _) => ResetPreview();
        PriceType.SelectionChanged += (_, _) => ResetPreview();
        Rows.TextChanged += (_, _) => ResetPreview();
        Reason.TextChanged += (_, _) => ResetPreview();
        Search.TextChanged += (_, _) => FilterStock();
        InitializeStockExpiry();
        ReceptionFilter.ItemsSource = new[] { "Все документы", "Требуют действия" };
        ReceptionFilter.SelectedIndex = 0;
        ReceptionFilter.SelectionChanged += (_, _) => RefreshReceptionView();
        Invoices.SelectionChanged += (_, _) =>
        {
            ClearInvoice();
            if (Invoices.SelectedItem is Choice<string> item)
                Run(() => OpenInvoice(item.Value));
        };
        InvoiceLines.SelectionChanged += (_, _) => ClearMap();
        Barcode.TextChanged += (_, _) => ClearMap();
        Scans.TextChanged += (_, _) => ClearScan();
        RegisterEmployeeLogin.TextChanged += (_, _) => ClearRegisterEmployee();
        RegisterTerminalId.TextChanged += (_, _) => ResetTerminalActions();
        Pages.SelectionChanged += (_, _) =>
        {
            if (Pages.SelectedItem != RegisterAccessPage)
                ClearRegisterSecretFields();
        };
        Closing += async (_, e) =>
        {
            if (readyToClose) return;
            if (active != null) { e.Cancel = true; active.Cancel(); return; }
            if (session == null) return;
            e.Cancel = true;
            Body.IsEnabled = false;
            await EndSession();
            readyToClose = true;
            Close();
        };
    }

    private void Cancel(object? sender, RoutedEventArgs e) => active?.Cancel();

    private async void Run(Func<Task> work, bool check = true)
    {
        if (active != null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        active = cts;
        Body.IsEnabled = false;
        CancelWork.IsVisible = true;
        StatusLine.Text = "Выполняется запрос…";
        try
        {
            if (check)
            {
                Api.SetToken(cts.Token);
                await Api.CheckSessionAsync();
            }
            await work();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await EndSession();
            StatusLine.Text = check ? "Сеанс завершён или изменились права. Войдите заново." : "Проверьте логин и пароль.";
        }
        catch (RpcException ex)
        {
            StatusLine.Text = ex.StatusCode switch
            {
                StatusCode.PermissionDenied => "Действие недоступно для вашей роли.",
                StatusCode.Aborted => "Данные изменились. Обновите снимок перед проведением.",
                StatusCode.NotFound => "Объект не найден. Проверьте код, склад и действующую цену.",
                StatusCode.AlreadyExists => "Конфликт данных. Проверьте существующий документ или сопоставление.",
                StatusCode.InvalidArgument or StatusCode.FailedPrecondition => $"Сервер отклонил запрос: {ex.Status.Detail}",
                _ => "Нет подтверждения от сервера. Перед повтором проверьте документ по UUID."
            };
        }
        catch (OperationCanceledException) { StatusLine.Text = "Ожидание прервано. Проверьте состояние документа по UUID."; }
        catch (FormatException error) { StatusLine.Text = error.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or ArgumentException)
        {
            StatusLine.Text = "Проверьте доступ к файлу, его формат и диапазон значений.";
        }
        finally
        {
            active = null;
            Body.IsEnabled = true;
            CancelWork.IsVisible = false;
        }
    }

    private void SignIn(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        var password = Password.Text ?? "";
        Password.Text = "";
        session = createClient(Server.Text?.Trim() ?? "");
        try
        {
            Api.SetToken(active!.Token);
            await Api.LoginAsync(Login.Text?.Trim() ?? "", password);
            var locations = await Api.StockApi.ListWarehousesAsync(new(), Api.Call);
            var suppliers = await Api.Pricing.ListCounterpartiesAsync(new() { Role = CounterpartyRole.Supplier }, Api.Call);
            var prices = await Api.Pricing.ListPriceTypesAsync(new(), Api.Call);
            Warehouse.ItemsSource = locations.Warehouses.Select(r => new Choice<string>(r.Id, r.Name)).ToArray();
            Supplier.ItemsSource = suppliers.Counterparties.Select(r => new Choice<string>(r.Id, $"{r.Name} · {r.TaxId}"))
                .Prepend(new("", "Без указания поставщика")).ToArray();
            Supplier.SelectedIndex = 0;
            LabelPrice.ItemsSource = PriceType.ItemsSource = prices.PriceTypes.Select(p => new Choice<string>(p.Id, p.Name)).ToArray();
            if (prices.PriceTypes.Count == 1) LabelPrice.SelectedIndex = PriceType.SelectedIndex = 0;
            var roles = Api.Rights;
            DetectLotWriteOffRecovery();
            Operations.IsVisible = roles.Clerk;
            UpdateLotWriteOffAction();
            RegisterAccessPage.IsVisible = Api.CanManageRegisterAccess;
            Identity.Text = $"{Api.User.Login}  ·  " + (roles.Clerk && roles.Accountant ? "Товаровед и бухгалтер"
                : roles.Clerk ? "Товаровед" : "Бухгалтер");
            LoginPanel.IsVisible = false;
            Desk.IsVisible = true;
            Pages.SelectedIndex = 0;
            if (locations.Warehouses.Count == 1) Warehouse.SelectedIndex = 0;
            StatusLine.Text = locations.Warehouses.Count switch
            {
                0 => "Склады не настроены.",
                1 => "Выберите действие или обновите журнал приёмки.",
                _ => "Выберите склад."
            };
        }
        catch { await EndSession(); throw; }
    }, false);

    private void SignOut(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        await EndSession();
        StatusLine.Text = "Сеанс завершён на этом компьютере.";
    }, false);

    private async Task EndSession()
    {
        var old = session;
        session = null;
        recoveryAwaiting = false;
        UpdateLotWriteOffAction();
        LoginPanel.IsVisible = true;
        Desk.IsVisible = false;
        RegisterAccessPage.IsVisible = false;
        RegisterEmployeeLogin.Text = NewRegisterEmployeeLogin.Text = RegisterTerminalId.Text = "";
        ClearRegisterEmployee();
        ClearRegisterSecretFields();
        Warehouse.ItemsSource = Supplier.ItemsSource = PriceType.ItemsSource = LabelPrice.ItemsSource = null;
        Login.Text = Password.Text = Identity.Text = DocumentId.Text = DocumentInfo.Text = "";
        AuditRows.ItemsSource = null;
        ClearWarehouse();
        ReceptionFilter.SelectedIndex = 0;
        if (old != null) await old.DisposeAsync();
    }

    private void ClearWarehouse()
    {
        CancelStockExpiry();
        Rows.Text = Reason.Text = Search.Text = "";
        ResetPreview();
        ClearReceptionJournal();
        stock = [];
        FilterStock();
        StatusLine.Text = "Обновите данные выбранного склада.";
    }

    private void FormChanged()
    {
        Reason.IsVisible = ActionKind == Operation.WriteOff;
        PriceType.IsVisible = ActionKind == Operation.Revalue;
        Supplier.IsVisible = ActionKind == Operation.Receipt;
        Hint.Text = "Каждая строка: " + (ActionKind switch
        {
            Operation.Count => "штрихкод;факт;себестоимость излишка;срок. Для нулевого остатка укажите 0.",
            Operation.WriteOff => "штрихкод;количество. Списание по FIFO.",
            Operation.Revalue => "штрихкод;новая базовая цена в рублях. Скидка сохраняется. С сегодняшнего дня для выбранного типа цены на всех складах.",
            _ => "штрихкод;количество;себестоимость в рублях;срок ГГГГ-ММ-ДД (необязательно)."
        });
        ResetPreview();
    }

    private void ResetPreview()
    {
        draft = null;
        Preview.ItemsSource = null;
        DraftInfo.Text = "";
        PostButton.IsEnabled = false;
    }

    private void ImportRows(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Сканирование · UTF-8, CSV или TSV" });
        if (files.Count == 0) { StatusLine.Text = ""; return; }
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        var buffer = new char[32769];
        var length = await reader.ReadBlockAsync(buffer, active!.Token);
        if (length == buffer.Length) throw new FormatException("Файл слишком большой (максимум 32 768 символов).");
        var data = new string(buffer, 0, length);
        Scan.Read(data, ActionKind);
        Rows.Text = data;
        StatusLine.Text = "Проверьте загруженные строки перед проведением.";
    });

    private DraftInput CurrentInput() => new(ActionKind, Location, (Supplier.SelectedItem as Choice<string>)?.Value ?? "",
        (PriceType.SelectedItem as Choice<string>)?.Value ?? "", Reason.Text?.Trim() ?? "", Rows.Text ?? "");

    private void Prepare(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        ResetPreview();
        draft = await Api.PrepareAsync(CurrentInput());
        Preview.ItemsSource = draft.Preview;
        DraftInfo.Text = $"Строк: {draft.Preview.Count}   ·   {draft.Id}";
        PostButton.IsEnabled = true;
        StatusLine.Text = "Документ не проведён. Сверьте склад, операцию и строки.";
    });

    private void Post(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        if (draft == null || draft.Input != CurrentInput()) throw new FormatException("Повторите проверку.");
        using var writeOffGate = draft.Input.Kind == Operation.WriteOff ? GuardNewFifoWriteOff() : null;
        DocumentId.Text = draft.Id;
        var reply = await Api.PostAsync(draft);
        ResetPreview();
        Rows.Text = "";
        stock = [];
        FilterStock();
        StatusLine.Text = $"Документ {reply.DocumentId} проведён{(reply.Duplicate ? " ранее" : "")}. Обновите остатки.";
    });
}
