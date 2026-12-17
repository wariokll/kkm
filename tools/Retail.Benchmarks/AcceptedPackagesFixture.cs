using System.Collections.Concurrent;
using System.Net;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Retail.Inventory.V1;
using Retail.Marking.V1;

// Creates stock through the normal marked-package acceptance RPC, backed by synthetic accepted,
// individually identified UTD lines. No ordinary receipt and no direct database seeding.
internal sealed class AcceptedPackagesFixture(CallInvoker admin)
{
    private readonly ConcurrentDictionary<string, object> documents = new();

    internal void Map(WebApplication app)
    {
        app.MapGet("/api/v4/true-api/doc/{id}/info", (string id, HttpContext ctx) =>
        {
            if (ctx.Request.Headers.Authorization != "Bearer gis-mt-fixture-only" || ctx.Request.Query["body"] != "true")
                return Results.Unauthorized();
            return documents.TryGetValue(id, out var doc) ? Results.Json(new[] { doc }) : Results.NotFound();
        });
    }

    internal WebApplication CreateHost()
    {
        var url = new Uri(Environment.GetEnvironmentVariable("Integrations__GisMt__BaseUrl")
            ?? throw new InvalidOperationException("Set a loopback GIS MT fixture URL."));
        if (!url.IsLoopback || url.Scheme != "http") throw new InvalidOperationException("Local GIS MT fixture required.");
        var host = WebApplication.CreateSlimBuilder();
        host.Logging.ClearProviders();
        host.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, url.Port));
        var app = host.Build();
        Map(app);
        return app;
    }

    internal async Task ReceiveAsync(string warehouse, AddReferenceRequest product, int group, long cost,
        string expiry, CancellationToken token, params string[] serials)
    {
        static string Id() => Guid.CreateVersion7().ToString();
        var id = "ON_SCHFDOP_" + Id();
        var supplier = await new Commercial.CommercialClient(admin).AddCounterpartyAsync(new()
        {
            Id = Id(), Name = "Synthetic UTD supplier", SourceId = Id(), SourceSystem = "accepted_package_fixture",
            Supplier = true, TaxId = "7800000000"
        }, cancellationToken: token);
        var marks = serials.Select(s => PiotEmulator.Scan(product.Barcode.PadLeft(14, '0'), s)).ToArray();
        documents[id] = new
        {
            number = id, receiverInn = "7700000000", senderInn = "7800000000", status = "CHECKED_OK", input = true,
            type = "UNIVERSAL_TRANSFER_DOCUMENT", productGroup = new[] { group == 8 ? "milk" : "water" },
            body = new { upd = "001", updDate = "2031-02-01T00:00:00Z", acceptanceCode = "1", productsTotal = marks.Length,
                products = marks.Select(scan => new { code = scan.Split('\u001d')[0], codeType = "EXEMPLARY", strNum = 1 }).ToArray() }
        };
        var line = new MarkingReceiptLot { LineNumber = 1, ProductId = product.Id, UnitCostKopecks = cost, ExpirationDate = expiry };
        line.DataMatrices.AddRange(marks);
        await new Marking.MarkingClient(admin).PostIncomingReceiptAsync(new()
        {
            DocumentId = Id(), Source = new() { ExternalDocumentId = id, ProductGroup = group },
            WarehouseId = warehouse, SupplierId = supplier.Id, Lots = { line }
        }, cancellationToken: token);
    }
}
