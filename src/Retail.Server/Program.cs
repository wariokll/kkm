using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
using Retail.Audit;
using Retail.Inventory;
using Retail.Server;
using Retail.Server.Access;
using Retail.Server.Integrations;
using Retail.Server.Integrations.Egais;
using Retail.Server.Integrations.Marking;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Journal")
    ?? throw new InvalidOperationException("Set ConnectionStrings__Journal to the PostgreSQL database.");
var port = builder.Configuration.GetValue("JournalPort", 5080);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenLocalhost(port, endpoint => endpoint.Protocols = HttpProtocols.Http2);
});
builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = 64 * 1024);
builder.Services.AddAuthentication(RetailTokenHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, RetailTokenHandler>(RetailTokenHandler.SchemeName, _ => { });
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddSingleton<IPasswordHasher<string>, PasswordHasher<string>>();
builder.Services.AddSingleton<AccountStore>();
builder.Services.AddSingleton<IRegisterReceiptAuthority>(services => services.GetRequiredService<AccountStore>());
builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<PostgresAuditJournal>();
builder.Services.AddSingleton<IntegrationStore>();
builder.Services.AddSingleton<IIntegrationSecrets, ConfigurationIntegrationSecrets>();
builder.Services.AddSingleton<UtmConnections>();
builder.Services.AddSingleton<IEgaisSaleTransport, UtmSaleTransport>();
builder.Services.AddSingleton<EgaisInboxStore>();
builder.Services.AddSingleton<PiotCodeCheck>();
builder.Services.AddSingleton<GisMtConnection>();
builder.Services.AddSingleton<GisMtIncomingReceipts>();
builder.Services.AddSingleton<GisMtWriteOffAdapter>();
if (!string.IsNullOrWhiteSpace(builder.Configuration["Integrations:GisMt:BaseUrl"]))
{
    builder.Services.AddSingleton<IIntegrationAdapter>(services => services.GetRequiredService<GisMtWriteOffAdapter>());
}
builder.Services.AddHttpClient(GisMtWriteOffAdapter.AdapterName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });
builder.Services.AddSingleton<IRegisterMarkingCheck>(services => services.GetRequiredService<PiotCodeCheck>());
builder.Services.AddHttpClient(PiotCodeCheck.ClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });
builder.Services.AddHttpClient(UtmInboxAdapter.AdapterName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
if (builder.Configuration.GetSection("Integrations:Utm").GetChildren().Any())
{
    builder.Services.AddSingleton<UtmInboxAdapter>();
    builder.Services.AddSingleton<IIntegrationAdapter>(services => services.GetRequiredService<UtmInboxAdapter>());
    builder.Services.AddHostedService<EgaisRegisterScheduler>();
}
if (builder.Configuration.GetValue("Integrations:EnableEmulator", false))
{
    builder.Services.AddSingleton<IIntegrationAdapter, ExchangeEmulator>();
}
builder.Services.AddHostedService<IntegrationWorker>();
builder.Services.AddInventory();

await using var app = builder.Build();
await app.Services.GetRequiredService<PostgresAuditJournal>().InitializeAsync();
await app.Services.GetRequiredService<AccountStore>().InitializeAsync(app.Configuration);
await app.Services.GetRequiredService<PostgresEventStore>().InitializeAsync();
await app.Services.GetRequiredService<IntegrationStore>().InitializeAsync();
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    if (remote?.IsIPv4MappedToIPv6 == true)
    {
        remote = remote.MapToIPv4();
    }

    if (!context.Request.IsHttps && (remote is null || !IPAddress.IsLoopback(remote)))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();
app.MapGrpcService<AccountService>();
app.MapGrpcService<AuditService>();
app.MapGrpcService<JournalService>();
app.MapGrpcService<IntegrationService>();
app.MapGrpcService<EgaisInboxService>();
app.MapGrpcService<MarkingService>();
await app.MapInventoryAsync();
await app.Services.GetRequiredService<EgaisInboxStore>().InitializeAsync();
await app.RunAsync();

