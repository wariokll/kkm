using Microsoft.Data.Sqlite;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private static int[] AgeRestrictedGroups()
    {
        var groups = Environment.GetEnvironmentVariable("RETAIL_AGE_GROUPS");
        if (string.IsNullOrWhiteSpace(groups))
        {
            return [];
        }
        return groups.Split(',', StringSplitOptions.TrimEntries)
            .Select(value => int.TryParse(value, out var group) && group > 0 ? group
                : throw new InvalidDataException("Проверьте RETAIL_AGE_GROUPS: нужны номера групп через запятую."))
            .ToArray();
    }

    private async Task<bool> EnsureAgeAsync(SaleBasket basket, RegisterSession session, StockCache cache)
    {
        if (!basket.RequiresAgeCheck)
        {
            return true;
        }

        SetBusy(true);
        try
        {
            var receipt = basket.ReceiptId;
            var latest = cache.LastAgeCheck(session.Origin, receipt);
            if (latest?.Decision == AgeDecision.Denied)
            {
                BasketMessage.Text = "Возраст не подтверждён. Уберите товары 18+ или отмените чек.";
                return false;
            }
            IMaxAgeProvider? provider = !_usesPoscenter && Environment.GetEnvironmentVariable("RETAIL_MAX_EMULATOR") == "1"
                ? new MaxAgeEmulator() : null;
            var dialog = new AgeVerificationWindow(basket, session.User, provider, latest?.Decision);
            if (!await dialog.ShowDialog<bool>(this) || !ReferenceEquals(_basket, basket) || basket.ReceiptId != receipt
                || !ReferenceEquals(_session, session))
            {
                BasketMessage.Text = "Оплата остановлена: возраст покупателя не подтверждён.";
                return false;
            }
            return await EnsureLocalRegisterAccessAsync(session);
        }
        catch (Exception problem) when (problem is SqliteException or IOException or CashPaymentException or OperationCanceledException)
        {
            BasketMessage.Text = "Не удалось записать проверку возраста. Оплата остановлена.";
            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }
}
