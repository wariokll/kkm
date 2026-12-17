using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
using Retail.Audit;
using Retail.Inventory;

if (args is ["exercise-before" or "exercise-after" or "check-unsupported" or "check-no-legacy", var address, var state])
{
    await Exercise.RunAsync(args[0], address, state);
    return;
}

if (args is not ["create" or "serve", var portText] ||
    !int.TryParse(portText, out var port) || port is < 1024 or > 65535)
{
    throw new ArgumentException("Expected create|serve <loopback port>, from the disposable acceptance script.");
}

var settings = FixtureSettings.Read();
var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.ConfigureKestrel(options =>
    options.Listen(IPAddress.Loopback, port, endpoint => endpoint.Protocols = HttpProtocols.Http2));
builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = 32 * 1024);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(settings.Database));
builder.Services.AddSingleton<PostgresAuditJournal>();
builder.Services.AddInventory();

await using var app = builder.Build();
var inventory = app.Services.GetRequiredService<PostgresInventory>();
await FixtureData.ClaimDatabaseAsync(inventory, settings, args[0] == "create");
await app.Services.GetRequiredService<PostgresAuditJournal>().InitializeAsync();
await app.Services.GetRequiredService<PostgresEventStore>().InitializeAsync(); // FK target only; the journal stays empty.
await inventory.InitializeAsync();
await FixtureData.InitializeAsync(inventory);

app.MapGrpcService<ExactLotService>(); // No stock, commercial, register, fiscal or legacy services.
await app.RunAsync();
