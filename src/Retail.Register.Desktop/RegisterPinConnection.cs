using Grpc.Core;

namespace Retail.Register.Desktop;

internal sealed class RegisterPinConnection(Uri endpoint, Guid registerId, string terminalKey, RegisterClientCertificate? certificate)
{
    internal static RegisterPinConnection FromSettings(Guid registerId, string? server = null)
    {
        server ??= Environment.GetEnvironmentVariable("RETAIL_SERVER_ADDRESS") ?? "http://127.0.0.1:5080";
        if (!Uri.TryCreate(server.Trim(), UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length != 0
            || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/"
            || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback))
        {
            throw new InvalidDataException("Для кассы укажите адрес HTTPS или локальный HTTP в RETAIL_SERVER_ADDRESS.");
        }

        if (Environment.GetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY") is not { Length: > 0 } key)
        {
            throw new InvalidDataException($"Касса {registerId:D} не подключена для входа по PIN. Обратитесь к администратору.");
        }

        var certificatePath = Environment.GetEnvironmentVariable("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH");
        var certificatePassword = Environment.GetEnvironmentVariable("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD");
        RegisterClientCertificate? certificate = null;
        if (certificatePath is not null || certificatePassword is not null)
        {
            if (endpoint.Scheme != "https") throw new InvalidDataException("Сертификат кассы требует адрес HTTPS.");
            certificate = new RegisterClientCertificate(certificatePath ?? "", certificatePassword ?? "");
        }

        return new RegisterPinConnection(endpoint, registerId, key, certificate);
    }

    internal async Task<IReadOnlyList<PinEmployee>> ListAsync(bool manager, string? excluding, CancellationToken token)
    {
        var employees = await RegisterSession.ListPinEmployeesAsync(endpoint, registerId, terminalKey, token, certificate);
        var role = manager ? "manager" : "cashier";
        return employees.Where(employee => employee.Roles.Contains(role) && employee.Id != excluding)
            .OrderBy(employee => employee.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(employee => employee.Id, StringComparer.Ordinal).ToArray();
    }

    internal Task<RegisterSession> OpenAsync(string employee, string pin, bool manager, CancellationToken token) =>
        manager ? RegisterSession.LoginManagerWithPinAsync(endpoint, registerId, terminalKey, employee, pin, token, certificate)
            : RegisterSession.LoginWithPinAsync(endpoint, registerId, terminalKey, employee, pin, token, certificate);

    internal static string Describe(Exception error) => error switch
    {
        RpcException { StatusCode: StatusCode.Unauthenticated } => "PIN не принят или касса не зарегистрирована.",
        RpcException { StatusCode: StatusCode.PermissionDenied } => "У сотрудника или кассы нет доступа к этой операции.",
        RpcException { StatusCode: StatusCode.ResourceExhausted } => "Слишком много попыток. Попробуйте позже.",
        RpcException { StatusCode: StatusCode.Unimplemented } => "Сервер не поддерживает вход по PIN. Обратитесь к администратору.",
        RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded } or OperationCanceledException
            => "Для входа по PIN требуется связь с сервером.",
        InvalidDataException => error.Message,
        _ => "Вход по PIN недоступен. Проверьте подключение кассы."
    };
}
