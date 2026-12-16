using Retail.Inventory.V1;
using Xunit;

namespace Retail.Register.Tests;

public sealed class FiscalDeviceStatusTests
{
    [Fact]
    public async Task ShiftAndStorageWarningsChangeAtTheirDeadlines()
    {
        var data = Directory.CreateTempSubdirectory("retail-fiscal-status-");
        try
        {
            var token = CancellationToken.None;
            var clock = new TestClock();
            var device = new CashFiscalEmulator(Path.Combine(data.FullName, "fiscal.db"), clock);
            var actor = new FiscalOperator(Guid.NewGuid(), "cashier");
            var start = clock.UtcNow;

            var initial = await device.ReadStatusAsync(token);
            Assert.Null(initial.OpenShift);
            Assert.Equal(new FiscalStorageStatus(start.AddDays(365), 100_000, FiscalLimitState.Normal, FiscalLimitState.Normal),
                initial.Storage);

            var shift = await device.OpenShiftAsync(Guid.NewGuid(), actor, token);
            var deadline = start.AddDays(1);
            clock.UtcNow = deadline.AddHours(-1).AddTicks(-1);
            Assert.Equal(new FiscalShiftStatus(shift, deadline, FiscalLimitState.Normal),
                (await device.ReadStatusAsync(token)).OpenShift);
            clock.UtcNow = deadline.AddHours(-1);
            Assert.Equal(FiscalLimitState.Approaching, (await device.ReadStatusAsync(token)).OpenShift?.Duration);
            clock.UtcNow = deadline;
            Assert.Equal(FiscalLimitState.Reached, (await device.ReadStatusAsync(token)).OpenShift?.Duration);

            Assert.False((await device.ReadXReportAsync(shift.Id, actor, token)).IsClosing);
            var zReport = await device.CloseShiftAsync(shift.Id, actor, token);
            Assert.True(zReport.IsClosing);
            Assert.Equal(zReport, await device.CloseShiftAsync(shift.Id, actor, token));
            Assert.Null((await device.ReadStatusAsync(token)).OpenShift);

            clock.UtcNow = initial.Storage.ExpiresAt.AddDays(-30).AddTicks(-1);
            Assert.Equal(FiscalLimitState.Normal, (await device.ReadStatusAsync(token)).Storage.Validity);
            clock.UtcNow = initial.Storage.ExpiresAt.AddDays(-30);
            Assert.Equal(FiscalLimitState.Approaching, (await device.ReadStatusAsync(token)).Storage.Validity);
            clock.UtcNow = initial.Storage.ExpiresAt;
            Assert.Equal(FiscalLimitState.Reached, (await device.ReadStatusAsync(token)).Storage.Validity);
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FiscalDocumentsUseStorageOnceAndSurviveDeviceRestart()
    {
        var data = Directory.CreateTempSubdirectory("retail-fiscal-capacity-");
        try
        {
            var token = CancellationToken.None;
            var clock = new TestClock();
            var database = Path.Combine(data.FullName, "fiscal.db");
            var device = new CashFiscalEmulator(database, clock, documentCapacity: 2);
            var actor = new FiscalOperator(Guid.NewGuid(), "cashier");
            var initial = await device.ReadStatusAsync(token);
            Assert.Equal(2, initial.Storage.DocumentsRemaining);
            Assert.Equal(FiscalLimitState.Approaching, initial.Storage.Capacity);

            var shift = await device.OpenShiftAsync(Guid.NewGuid(), actor, token);
            var product = new BasketProduct("product", "Товар", "pc", 0);
            var price = new BasketPrice("price", 110, true, "vat-10", VatTreatment.Rate, 1000);
            var receipt = new CashReceipt(Guid.NewGuid(), Guid.NewGuid(), "register", "epoch", "warehouse", "retail",
                actor.Id.ToString(), actor.Login, clock.UtcNow, [new BasketLine(product, price, 1000, 110, 10)], 110, 10, 110, 0,
                shift.Id);
            var confirmation = await device.FiscalizeSaleAsync(receipt, token);
            Assert.Equal(confirmation, await device.FiscalizeSaleAsync(receipt, token));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                device.FiscalizeSaleAsync(receipt with { CashReceivedKopecks = 120, ChangeKopecks = 10 }, token));
            Assert.Equal(1, (await device.ReadStatusAsync(token)).Storage.DocumentsRemaining);

            await device.FiscalizeSaleAsync(receipt with { Id = Guid.NewGuid() }, token);
            clock.UtcNow = clock.UtcNow.AddMinutes(1);
            var restarted = new CashFiscalEmulator(database, clock);
            var afterRestart = await restarted.ReadStatusAsync(token);
            Assert.Equal(initial.DeviceId, afterRestart.DeviceId);
            Assert.Equal(initial.Storage.ExpiresAt, afterRestart.Storage.ExpiresAt);
            Assert.Equal(FiscalLimitState.Reached, afterRestart.Storage.Capacity);
            Assert.Equal(0, afterRestart.Storage.DocumentsRemaining);
            Assert.Equal(confirmation, await restarted.FiscalizeSaleAsync(receipt, token));
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
