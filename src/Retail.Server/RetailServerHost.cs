using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
using Retail.Audit;
using Retail.Inventory;
using Retail.Server.Access;
using Retail.Server.Integrations;
using Retail.Server.Integrations.Egais;
using Retail.Server.Integrations.Marking;

namespace Retail.Server;

internal static class RetailServerHost
{
    internal static async Task RunAsync(string[] args, TimeProvider? serverClock = null)
    {
        if (args is ["--deployment-capabilities"])
        {
            Console.WriteLine("retail-deployment:1");
            return;
        }

        var migrateOnly = args is ["--migrate-only"]; // No listener or background workers.
        var builder = WebApplication.CreateBuilder(migrateOnly ? [] : args);
        var connectionString = builder.Configuration.GetConnectionString("Journal")
            ?? throw new InvalidOperationException("Set ConnectionStrings__Journal to the PostgreSQL database.");
        // Offline updates keep credentials out of release artifacts. The launcher
        // selects only the database; host and account remain under site control.
        if (builder.Configuration["RetailDeployment:Database"] is { } deployedDatabase)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(deployedDatabase, @"\A[A-Za-z_][A-Za-z0-9_]{0,62}\z"))
            {
                throw new InvalidOperationException("Invalid deployment database name.");
            }

            connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Database = deployedDatabase }.ConnectionString;
        }

        var port = builder.Configuration.GetValue("JournalPort", 5080);
        using var registerTls = migrateOnly ? null : RegisterTlsEndpoint.Load(builder.Configuration, port);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenLocalhost(port, endpoint => endpoint.Protocols = HttpProtocols.Http2);
            registerTls?.Listen(options);
        });
        builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = 64 * 1024);
        builder.Services.AddAuthentication(RetailTokenHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, RetailTokenHandler>(RetailTokenHandler.SchemeName, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        builder.Services.AddSingleton<IPasswordHasher<string>, PasswordHasher<string>>();
        builder.Services.AddSingleton<AccountStore>();
        builder.Services.AddSingleton(registerTls?.PinCertificatePolicy ?? RegisterPinCertificatePolicy.Disabled);
        builder.Services.AddSingleton<IRegisterReceiptAuthority>(services => services.GetRequiredService<AccountStore>());
        builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(connectionString));
        builder.Services.AddHealthChecks().AddCheck<JournalDatabaseHealth>("postgres", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));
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
        if (serverClock is not null) builder.Services.AddSingleton(serverClock);
        builder.Services.AddInventory();

        await using var app = builder.Build();
        // Both normal and migration-only starts must refuse a future schema before any subsystem writes.
        await InventorySchema.CheckStartupAsync(app.Services.GetRequiredService<NpgsqlDataSource>());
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
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
        app.MapGrpcService<AccountService>();
        app.MapGrpcService<AuditService>();
        app.MapGrpcService<JournalService>();
        app.MapGrpcService<IntegrationService>();
        app.MapGrpcService<EgaisInboxService>();
        app.MapGrpcService<MarkingService>();
        await app.MapInventoryAsync();
        await app.Services.GetRequiredService<EgaisInboxStore>().InitializeAsync();
        if (migrateOnly)
        {
            await using var check = app.Services.GetRequiredService<NpgsqlDataSource>()
                .CreateCommand("SELECT max(version) FROM public.inventory_schema;");
            Console.WriteLine($"retail-schema:{await check.ExecuteScalarAsync()}");
            return;
        }

        await app.RunAsync();

    }
}
