using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Retail.Access.V1;

internal static class BenchmarkAccess
{
    public static async Task<CallInvoker> AdminAsync(GrpcChannel channel, Uri endpoint, CancellationToken token,
        bool required = true)
    {
        var login = Environment.GetEnvironmentVariable("RetailAdmin__Login");
        var password = Environment.GetEnvironmentVariable("RetailAdmin__Password");
        if (string.IsNullOrEmpty(login) || string.IsNullOrEmpty(password))
        {
            if (!required && login is null && password is null)
            {
                return channel.CreateCallInvoker();
            }

            throw new InvalidOperationException("Set RetailAdmin__Login and RetailAdmin__Password for the benchmark.");
        }

        return Authorized(channel, await LoginAsync(channel, endpoint, login, password, token));
    }

    public static async Task<Session> LoginAsync(GrpcChannel channel, Uri endpoint, string login, string password,
        CancellationToken token)
    {
        if (endpoint.Scheme == "http" && !endpoint.IsLoopback)
        {
            throw new ArgumentException("Use HTTPS or loopback HTTP for account verification.");
        }

        return await new Accounts.AccountsClient(channel).LoginAsync(
            new LoginRequest { Login = login, Password = password }, cancellationToken: token);
    }

    public static CallInvoker Authorized(GrpcChannel channel, Session session) =>
        channel.Intercept(headers =>
        {
            headers.Add("authorization", "Bearer " + session.Token);
            return headers;
        });
}
