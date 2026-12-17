using System.Security.Cryptography;
using System.Text.Json;
using Retail.Inventory.V1;
using Retail.Register;

internal static class PilotShiftEvidenceFixture
{
    internal static async Task CreateAsync(string target)
    {
        if (Environment.GetEnvironmentVariable("KKM_PILOT_SHIFT_EVIDENCE_FIXTURE") != "disposable-emulator-only" ||
            !OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(target) || !Directory.Exists(target) ||
            Directory.EnumerateFileSystemEntries(target).Any() ||
            new[] { "RETAIL_SQLITE_KEY_FILE", "RETAIL_SQLCIPHER_LIBRARY", "RETAIL_SQLCIPHER_SHA256" }
                .Any(name => Environment.GetEnvironmentVariable(name) is not null))
            throw new InvalidOperationException("Use an explicitly disposable empty Linux fixture directory.");

        var sources = Directory.CreateDirectory(Path.Combine(target, "source"));
        var closed = Directory.CreateDirectory(Path.Combine(target, "closed"));
        var open = Directory.CreateDirectory(Path.Combine(target, "open"));
        var token = CancellationToken.None;
        var entries = new List<object>();
        for (var index = 1; index <= 3; index++)
        {
            var clock = new FixtureClock(new DateTimeOffset(2025, 1, 8, 20, index == 1 ? 58 : 2, 0, TimeSpan.Zero));
            var source = Path.Combine(sources.FullName, $"fiscal-{index}.db");
            var emulator = new CashFiscalEmulator(source, clock);
            var actor = new FiscalOperator(Guid.NewGuid(), "not-exported-fixture-actor");
            var shift = await emulator.OpenShiftAsync(Guid.NewGuid(), actor, token);
            var product = new BasketProduct("synthetic", "not-exported-fixture-product", "pc", 0);
            var price = new BasketPrice("price", 110, true, "vat-10", VatTreatment.Rate, 1000);
            clock.Now = clock.Now.AddMinutes(1);
            var sale = new CashReceipt(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "epoch", "warehouse", "retail",
                actor.Id.ToString(), actor.Login, clock.Now, [new BasketLine(product, price, 1000, 110, 10)], 110, 10, 110, 0,
                shift.Id);
            var first = await emulator.FiscalizeSaleAsync(sale, token);
            if (first != await emulator.FiscalizeSaleAsync(sale, token)) throw new InvalidOperationException("Duplicate fiscal fixture.");
            if (index == 1)
            {
                clock.Now = clock.Now.AddMinutes(2);
                var refund = sale with { Id = Guid.NewGuid(), OriginalReceiptId = sale.Id, CashReceivedKopecks = 0, CreatedAt = clock.Now };
                await emulator.FiscalizeSaleAsync(refund, token);
            }
            clock.Now = clock.Now.AddMinutes(2);
            if (index != 3) await emulator.CloseShiftAsync(shift.Id, actor, token);
            // Close/checkpoint all pooled handles before making explicit copies.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (new[] { "-wal", "-shm", "-journal" }.Any(suffix => File.Exists(source + suffix)))
                throw new InvalidOperationException("A fresh fixture is not closed/checkpointed.");
            var name = $"snapshot-{index}.sqlite";
            var copy = Path.Combine(index == 3 ? open.FullName : closed.FullName, name);
            File.Copy(source, copy);
            File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var entry = new { file = name, sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(copy))),
                device_uuid = shift.DeviceId.ToString(), store = $"SYNTHETIC-0{index}",
                register = "R01", time_zone = "Europe/Moscow" };
            if (index != 3) entries.Add(entry);
            else Save(open.FullName, [entry]);
        }
        Save(closed.FullName, entries);

        static void Save(string folder, IEnumerable<object> entries) =>
            File.WriteAllBytes(Path.Combine(folder, "manifest.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { format = 1, copies = entries }));
    }

    private sealed class FixtureClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
