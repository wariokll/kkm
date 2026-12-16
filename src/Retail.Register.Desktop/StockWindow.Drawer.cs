using Avalonia.Interactivity;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private DrawerCommand? _pendingDrawerMovement;

    private async void OnDepositCash(object? sender, RoutedEventArgs args) =>
        await MoveDrawerCashAsync(FiscalCashMovementKind.Deposit);

    private async void OnWithdrawCash(object? sender, RoutedEventArgs args) =>
        await MoveDrawerCashAsync(FiscalCashMovementKind.Withdrawal);

    private Task MoveDrawerCashAsync(FiscalCashMovementKind kind)
    {
        if (_busy || _openShift is not { } shift)
        {
            return Task.CompletedTask;
        }

        if (!TryReadCash(DrawerAmount.Text, out var amount) || amount <= 0)
        {
            DrawerOperationText.Text = "Укажите положительную сумму в рублях и копейках.";
            return Task.CompletedTask;
        }

        return RunShiftCommandAsync(async (_, actor, token) =>
        {
            var request = _pendingDrawerMovement ??= new DrawerCommand(Guid.CreateVersion7(), shift.Id, kind, amount);
            try
            {
                var movement = await _fiscalDevice.MoveCashAsync(request.Id, request.ShiftId, actor, request.Kind, request.Amount, token);
                _pendingDrawerMovement = null;
                DrawerAmount.Clear();
                DrawerOperationText.Text = "";
                DisplayLastCashMovement(movement);
            }
            catch (FiscalShiftException problem)
            {
                _pendingDrawerMovement = null;
                DrawerOperationText.Text = DescribeShiftError(problem);
            }
            catch (Exception problem) when (IsOperationError(problem))
            {
                DrawerOperationText.Text = "Повторите выбранную операцию, чтобы получить подтверждение ККТ.";
            }
            finally
            {
                UpdateDrawerControls();
            }
        });
    }

    private void UpdateDrawerControls()
    {
        var shiftOpen = _openShift is not null;
        DrawerAmount.IsEnabled = shiftOpen;
        DrawerAmount.IsReadOnly = _pendingDrawerMovement is not null;
        DepositCashButton.IsEnabled = shiftOpen && _pendingDrawerMovement?.Kind != FiscalCashMovementKind.Withdrawal;
        WithdrawCashButton.IsEnabled = shiftOpen && _pendingDrawerMovement?.Kind != FiscalCashMovementKind.Deposit;
        CloseShiftButton.IsEnabled = shiftOpen && _pendingDrawerMovement is null;
    }

    private void DisplayLastCashMovement(FiscalCashMovement? movement)
    {
        if (movement is null)
        {
            LastCashMovementText.Text = "";
            return;
        }

        var action = movement.Kind == FiscalCashMovementKind.Deposit ? "Внесено" : "Изъято";
        LastCashMovementText.Text = $"{action} {FormatMoney(movement.AmountKopecks)} · "
            + $"{movement.Operator.Login} · {movement.RecordedAt.ToLocalTime():dd.MM HH:mm:ss}";
    }

    private sealed record DrawerCommand(Guid Id, Guid ShiftId, FiscalCashMovementKind Kind, long Amount);
}
