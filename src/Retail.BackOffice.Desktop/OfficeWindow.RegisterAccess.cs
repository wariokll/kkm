using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Retail.Access.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private User? employeeForPin;

    private void FindRegisterEmployee(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        ClearRegisterEmployee();
        var login = (RegisterEmployeeLogin.Text ?? "").Trim();
        if (login.Length == 0) throw new FormatException("Укажите логин сотрудника для поиска.");

        var employee = await Api.FindRegisterEmployeeAsync(login);
        if (!employee.Roles.Any(role => role is "cashier" or "manager"))
            throw new FormatException("Этой учётной записи сначала нужна роль кассира или менеджера.");

        SelectRegisterEmployee(employee);
        StatusLine.Text = "Сотрудник найден. Укажите его имя для кассы.";
    });

    private void CreateRegisterEmployee(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var login = (NewRegisterEmployeeLogin.Text ?? "").Trim();
        var password = NewRegisterEmployeePassword.Text ?? "";
        NewRegisterEmployeePassword.Text = "";
        if (login.Length == 0 || password.Length == 0)
            throw new FormatException("Введите логин и пароль новой учётной записи.");

        var roles = new List<string>(2);
        if (NewRegisterEmployeeCashier.IsChecked == true) roles.Add("cashier");
        if (NewRegisterEmployeeManager.IsChecked == true) roles.Add("manager");
        var employee = await Api.CreateRegisterEmployeeAsync(login, password, roles.ToArray());
        RegisterEmployeeLogin.Text = employee.Login;
        NewRegisterEmployeeLogin.Text = "";
        SelectRegisterEmployee(employee);
        StatusLine.Text = "Учётная запись создана. Назначьте сотруднику кассовый PIN.";
    });

    private void SelectRegisterEmployee(User employee)
    {
        employeeForPin = employee;
        EmployeePinEdit.IsEnabled = true;
        RegisterEmployeeInfo.Text = employee.Login + " · " +
            string.Join(", ", employee.Roles.Where(role => role is "cashier" or "manager")
                .Select(role => role == "cashier" ? "кассир" : "менеджер"));
        RegisterEmployeeName.Text = employee.Login;
    }

    private void SaveRegisterPin(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var employee = employeeForPin ?? throw new FormatException("Сначала найдите сотрудника.");
        var pin = RegisterEmployeePin.Text ?? "";
        var again = RegisterEmployeePinAgain.Text ?? "";
        RegisterEmployeePin.Text = RegisterEmployeePinAgain.Text = "";
        var name = (RegisterEmployeeName.Text ?? "").Trim();
        if (name.Length == 0) throw new FormatException("Введите имя сотрудника для списка на кассе.");
        if (pin.Length == 0 || !pin.All(char.IsAsciiDigit))
            throw new FormatException("PIN должен состоять из цифр от 0 до 9.");
        if (!string.Equals(pin, again, StringComparison.Ordinal))
            throw new FormatException("PIN и повтор не совпадают.");

        await Api.SetRegisterPinAsync(employee.Id, name, pin);
        StatusLine.Text = "PIN назначен. Сотрудник сможет выбрать своё имя на зарегистрированной кассе.";
    });

    private void RevokeRegisterPin(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var employee = employeeForPin ?? throw new FormatException("Сначала найдите сотрудника.");
        if (ConfirmPinRevocation.IsChecked != true) throw new FormatException("Подтвердите отзыв PIN.");
        ConfirmPinRevocation.IsChecked = false;
        RegisterEmployeePin.Text = RegisterEmployeePinAgain.Text = "";
        await Api.RevokeRegisterPinAsync(employee.Id);
        StatusLine.Text = "PIN отозван. Пароль АРМ не изменён.";
    });

    private void ProvisionRegisterTerminal(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var id = ConfirmedRegisterId();
        ResetTerminalActions();
        RegisterTerminalKey.Text = await Api.ProvisionRegisterTerminalAsync(id);
        RegisterTerminalKeyResult.IsVisible = true;
        StatusLine.Text = "Новый ключ готов. Скопируйте его сейчас в защищённую конфигурацию кассы.";
    });

    private void RevokeRegisterTerminal(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var id = ConfirmedRegisterId();
        ResetTerminalActions();
        await Api.RevokeRegisterTerminalAsync(id);
        StatusLine.Text = "Ключ кассы отозван.";
    });

    private Guid ConfirmedRegisterId()
    {
        if (!Guid.TryParseExact((RegisterTerminalId.Text ?? "").Trim(), "D", out var id) || id == Guid.Empty)
            throw new FormatException("Укажите UUID терминала с экрана входа кассы.");
        if (ConfirmRegisterTerminalChange.IsChecked != true)
            throw new FormatException("Подтвердите выпуск или отзыв ключа терминала.");
        return id;
    }

    private void CopyRegisterTerminalKey(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        if (string.IsNullOrEmpty(RegisterTerminalKey.Text) || Clipboard is not { } clipboard)
            throw new FormatException("Ключ или буфер обмена недоступен.");
        await clipboard.SetTextAsync(RegisterTerminalKey.Text);
        StatusLine.Text = "Ключ скопирован. После настройки очистите буфер обмена на рабочем месте.";
    });

    private void ClearRegisterTerminalKey(object? sender, RoutedEventArgs args)
    {
        ResetTerminalActions();
        StatusLine.Text = "Ключ скрыт и очищен из формы.";
    }

    private void ResetTerminalActions()
    {
        ConfirmRegisterTerminalChange.IsChecked = false;
        RegisterTerminalKey.Text = "";
        RegisterTerminalKeyResult.IsVisible = false;
    }

    private void ClearRegisterSecretFields()
    {
        RegisterEmployeePin.Text = RegisterEmployeePinAgain.Text = NewRegisterEmployeePassword.Text = "";
        ConfirmPinRevocation.IsChecked = false;
        ResetTerminalActions();
    }

    private void ClearRegisterEmployee()
    {
        employeeForPin = null;
        EmployeePinEdit.IsEnabled = false;
        RegisterEmployeeInfo.Text = RegisterEmployeeName.Text = "";
        RegisterEmployeePin.Text = RegisterEmployeePinAgain.Text = "";
        ConfirmPinRevocation.IsChecked = false;
    }
}
