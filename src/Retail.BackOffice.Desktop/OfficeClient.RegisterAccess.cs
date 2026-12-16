using Retail.Access.V1;

namespace Retail.BackOffice.Desktop;

internal sealed partial class OfficeClient
{
    internal bool CanManageRegisterAccess => User.Roles.Contains("admin");

    internal async Task<User> FindRegisterEmployeeAsync(string login)
    {
        RequireRegisterAdmin();
        return await accounts.FindUserByLoginAsync(new FindUserByLoginRequest { Login = login }, Call);
    }

    internal async Task<User> CreateRegisterEmployeeAsync(string login, string password, string[] roles)
    {
        RequireRegisterAdmin();
        if (roles.Length == 0 || roles.Any(role => role is not ("cashier" or "manager")))
            throw new FormatException("Можно назначить только роли кассира и менеджера.");
        var request = new CreateUserRequest { Login = login, Password = password };
        request.Roles.Add(roles);
        return await accounts.CreateUserAsync(request, Call);
    }

    internal async Task SetRegisterPinAsync(string userId, string displayName, string pin)
    {
        RequireRegisterAdmin();
        await accounts.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = userId, DisplayName = displayName, Pin = pin }, Call);
    }

    internal async Task RevokeRegisterPinAsync(string userId)
    {
        RequireRegisterAdmin();
        await accounts.RevokeRegisterPinAsync(new RevokeRegisterPinRequest { UserId = userId }, Call);
    }

    internal async Task<string> ProvisionRegisterTerminalAsync(Guid id)
    {
        RequireRegisterAdmin();
        var reply = await accounts.ProvisionRegisterTerminalAsync(new ProvisionRegisterTerminalRequest { RegisterId = id.ToString() }, Call);
        return reply.TerminalKey;
    }

    internal async Task RevokeRegisterTerminalAsync(Guid id)
    {
        RequireRegisterAdmin();
        await accounts.RevokeRegisterTerminalAsync(new ProvisionRegisterTerminalRequest { RegisterId = id.ToString() }, Call);
    }

    private void RequireRegisterAdmin()
    {
        if (!CanManageRegisterAccess) throw new FormatException("Только администратор может управлять доступом к кассе.");
    }
}
