using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.Register.Tests;

public sealed class ReceiptQueueTests : IDisposable
{
    private const string Origin = "https://queue-fixture.test";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"receipt-queue-{Guid.NewGuid():N}.sqlite");
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    [Fact]
    public void CashApprovalIntentSurvivesRestartWithoutReallocatingTheOperation()
    {
        var request = new ApproveRegisterReturnRequest
        {
            CashierId = Guid.NewGuid().ToString(),
            Receipt = new SubmitRegisterReturnRequest { ReceiptId = Guid.CreateVersion7().ToString(),
                OriginalReceiptId = Guid.NewGuid().ToString(), TotalKopecks = 83, VatKopecks = 8 }
        };
        var intent = new CashApprovalIntent(Guid.NewGuid().ToString(), "manager", request);
        Assert.True(new StockCache(_file).RememberCashApprovalIntent(Origin, intent));
        var reopened = new StockCache(_file);
        Assert.Equal(intent, reopened.ReadCashApprovalIntent(Origin, request.CashierId));
        Assert.False(reopened.RememberCashApprovalIntent(Origin, intent));
        Assert.Null(reopened.ReadCashApprovalIntent(Origin, "another cashier"));
        var changed = request.Clone();
        changed.Receipt.ReceiptId = Guid.CreateVersion7().ToString();
        Assert.Throws<InvalidDataException>(() => reopened.RememberCashApprovalIntent(Origin, intent with { Request = changed }));
        reopened.ForgetRejectedCashApprovalIntent(Origin, changed);
        Assert.Equal(intent, reopened.ReadCashApprovalIntent(Origin, request.CashierId));
        reopened.ForgetRejectedCashApprovalIntent(Origin, request);
        Assert.Null(reopened.ReadCashApprovalIntent(Origin, request.CashierId));
    }

    [Fact]
    public void AdditiveV13MigrationNeverReadsReceiptBlobsOrChangesReplayOrder()
    {
        _ = new StockCache(_file);
        var cashier = new User { Id = "cashier-a", Roles = { "cashier" } };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        using (var sqlite = Open())
        {
            Write(sqlite, """
                DROP INDEX cash_queue_rejected;
                ALTER TABLE cash_sale DROP COLUMN queue_created_at_utc_ms;
                PRAGMA user_version=13;
                """);
            Write(sqlite, """
                INSERT INTO cash_sale(receipt_id, server, cashier_id, receipt, event, event_sha256)
                VALUES ($first, $origin, 'cashier-a', X'FF00', X'FB01', X'10'),
                       ($second, $origin, 'cashier-a', X'FF02', X'FB03', X'20');
                """, ("$first", first.ToString()), ("$second", second.ToString()), ("$origin", Origin));
        }

        var cache = new StockCache(_file);
        var originalPending = cache.ReadPendingCashSales(Origin, cashier.Id, includeOtherCashiers: false, 0);
        var page = cache.ReadReceiptQueuePage(Origin, cashier);
        Assert.Equal(new[] { first, second }, page.OwnReceipts.Select(row => row.ReceiptId));
        Assert.All(page.OwnReceipts, row =>
        {
            Assert.Null(row.CreatedAt);
            Assert.Equal(QueuedReceiptStage.AwaitingServer, row.Stage);
        });
        var after = cache.ReadPendingCashSales(Origin, cashier.Id, includeOtherCashiers: false, 0);
        Assert.Equal(originalPending.Select(row => row.Sequence), after.Select(row => row.Sequence));
        Assert.Equal(new[] { "FB01", "FB03" }, after.Select(row => Convert.ToHexString(row.Payload)));
        Assert.Equal(new[] { "10", "20" }, after.Select(row => Convert.ToHexString(row.Checksum!)));
        using var check = Open();
        using var command = check.CreateCommand();
        command.CommandText = "SELECT group_concat(hex(receipt), ',') FROM (SELECT receipt FROM cash_sale ORDER BY sequence);";
        Assert.Equal("FF00,FF02", command.ExecuteScalar());
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(14L, command.ExecuteScalar());
    }

    [Fact]
    public void QueuePagesAreCappedAndOtherCashiersRemainAnAggregate()
    {
        var cache = new StockCache(_file);
        var operatorA = new User { Id = "owner", Roles = { "cashier", "admin" } };
        var operatorB = new User { Id = "b", Roles = { "cashier" } };
        var rejected = Guid.NewGuid();
        var pending = Guid.NewGuid();
        var relatedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_801_100_000_123);
        using (var connection = Open())
        {
            Write(connection, """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 145)
                INSERT INTO cash_sale(receipt_id, server, cashier_id, receipt, event)
                SELECT printf('019c0a00-0000-7000-8000-%012d', i), $server, 'owner', X'FF', X'FF' FROM n;
                INSERT INTO cash_marked_cancellation(receipt_id, server, cashier_id, shift_id, request)
                SELECT receipt_id, server, cashier_id, 'fixture', X'11' FROM cash_sale;
                """, ("$server", Origin));
            Seed(connection, rejected, Origin, operatorA.Id, (int)StatusCode.DataLoss, relatedAt.ToUnixTimeMilliseconds());
            Seed(connection, pending, Origin, operatorA.Id, null, null);
            Write(connection, "UPDATE cash_sale SET return_of = $source WHERE receipt_id = $id;" +
                "INSERT INTO cash_sale_fiscal(receipt_id) VALUES ($id);",
                ("$id", pending.ToString()), ("$source", rejected.ToString()));
            for (var index = 0; index < 11; index++)
                Seed(connection, Guid.NewGuid(), Origin, operatorA.Id, null, null);
            for (var index = 0; index < 108; index++)
                Seed(connection, Guid.NewGuid(), Origin, operatorB.Id, (int)StatusCode.FailedPrecondition, null);
            Seed(connection, Guid.NewGuid(), "https://different-origin.test", operatorA.Id, null, null);
        }

        var emptyScanPage = cache.ReadReceiptQueuePage(Origin, operatorA);
        Assert.Empty(emptyScanPage.OwnReceipts);
        Assert.NotNull(emptyScanPage.Next);
        Assert.True(emptyScanPage.OtherRejectedIsLowerBound);
        Assert.Equal(100, emptyScanPage.OtherRejectedCount);
        var own = cache.ReadReceiptQueuePage(Origin, operatorA, emptyScanPage.Next!.Value);
        Assert.Equal(StockCache.ReceiptQueuePageSize, own.OwnReceipts.Count);
        Assert.Equal(new QueuedReceiptSummary(rejected, QueuedReceiptKind.Sale, QueuedReceiptStage.NeedsReview,
            relatedAt, QueuedReceiptReason.IntegrityCheckFailed), own.OwnReceipts[0]);
        Assert.Equal(new QueuedReceiptSummary(pending, QueuedReceiptKind.Return, QueuedReceiptStage.AwaitingFiscalConfirmation,
            null, QueuedReceiptReason.FiscalConfirmationMissing), own.OwnReceipts[1]);
        var end = cache.ReadReceiptQueuePage(Origin, operatorA, own.Next!.Value);
        Assert.Single(end.OwnReceipts);
        Assert.Null(end.Next);

        var asOther = cache.ReadReceiptQueuePage(Origin, operatorB);
        Assert.DoesNotContain(asOther.OwnReceipts, row => row.ReceiptId == rejected || row.ReceiptId == pending);
        Assert.Equal(1, asOther.OtherRejectedCount);
        Assert.Single(cache.ReadReceiptQueuePage("https://different-origin.test", operatorA).OwnReceipts);
        Assert.Throws<UnauthorizedAccessException>(() =>
            cache.ReadReceiptQueuePage(Origin, new User { Id = operatorA.Id, Roles = { "manager", "admin" } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.ReadReceiptQueuePage(Origin, operatorA, -1));
        Assert.Throws<OperationCanceledException>(() => cache.ReadReceiptQueuePage(Origin, operatorA, 0, new(true)));
    }

    private static void Seed(SqliteConnection connection, Guid receipt, string origin, string owner, int? reason, long? when)
    {
        Write(connection, """
            INSERT INTO cash_sale(receipt_id, server, cashier_id, receipt, event, last_rejection, queue_created_at_utc_ms)
            VALUES ($id, $origin, $owner, X'FFAA', X'FFEE', $reason, $when);
            """, ("$id", receipt.ToString()), ("$origin", origin), ("$owner", owner),
            ("$reason", (object?)reason ?? DBNull.Value), ("$when", (object?)when ?? DBNull.Value));
    }

    private static void Write(SqliteConnection sqlite, string sql, params (string Name, object Value)[] values)
    {
        using var command = sqlite.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    public void Dispose() => File.Delete(_file);
}
