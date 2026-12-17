using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    [Fact]
    public async Task CashierReadsOnlyTheirQueueAndOldReadCannotAppearAfterRelogin()
    {
        const string origin = "http://127.0.0.1:51865";
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var scratch = Path.Combine(Path.GetTempPath(), $"receipt-queue-touch-{Guid.NewGuid():N}");
        var database = Path.Combine(Directory.CreateDirectory(scratch).FullName, "stock-cache.db");
        var cache = new StockCache(database);
        var firstId = Guid.NewGuid();
        var legacyId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var invisibleOriginId = Guid.NewGuid();
        using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        sqlite.Open();
        var exactTime = DateTimeOffset.FromUnixTimeMilliseconds(1_811_111_000_123);
        Add(firstId, origin, "alpha", null, exactTime, false);
        Add(legacyId, origin, "alpha", StatusCode.DataLoss, null, true);
        for (var index = 0; index < 11; index++) Add(Guid.NewGuid(), origin, "alpha", null, exactTime, true);
        Add(otherId, origin, "beta", StatusCode.PermissionDenied, exactTime, true);
        Add(invisibleOriginId, "http://localhost:51865", "alpha", StatusCode.NotFound, exactTime, true);
        var checksum = Snapshot();
        using var network = new QueueNoNetwork();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var envData = Environment.GetEnvironmentVariable("RETAIL_REGISTER_DATA");
        var envKey = Environment.GetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY");
        try
        {
            await headless.Dispatch(async () =>
            {
                Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", scratch);
                Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", null);
                var window = new StockWindow { Width = 640, Height = 450 };
                window.Show();
                try
                {
                    await Ready(() => window.FindControl<UserControl>("SignInPanel")!.IsEnabled &&
                        window.FindControl<TextBlock>("Message")!.Text?.Length > 0);
                    using var alpha = SyntheticSession("alpha", "cashier");
                    Enter(alpha);
                    Tap(window, Find<TabItem>(window, "RegisterReceiptQueueTab"));
                    await Ready(() => Find<Button>(window, "ReceiptQueueReload").IsEnabled);
                    var items = Find<ItemsControl>(window, "ReceiptQueueItems");
                    Assert.Equal(12, items.ItemCount);
                    var page = VisibleRows();
                    Assert.Contains(firstId.ToString(), page);
                    Assert.Contains(legacyId.ToString(), page);
                    Assert.Contains("ждёт подтверждения ККТ", page);
                    Assert.Contains("проверка целостности", page);
                    Assert.Contains("время не записано", page);
                    Assert.Contains(exactTime.ToLocalTime().ToString("dd.MM.yyyy"), page);
                    Assert.DoesNotContain(otherId.ToString(), page);
                    Assert.DoesNotContain(invisibleOriginId.ToString(), page);
                    Assert.DoesNotContain("secret@example.test", page);
                    Assert.Contains(": 1.", Find<TextBlock>(window, "ReceiptQueueOther").Text);
                    Assert.False(window.FindControl<Button>("RegisterSyncButton")!.IsEffectivelyVisible);
                    var controls = ((Grid)Find<TabItem>(window, "RegisterReceiptQueueTab").Content!).GetVisualDescendants().OfType<Button>()
                        .Where(b => AutomationProperties.GetAutomationId(b) is not null).ToArray();
                    Assert.Equal(new[] { "ReceiptQueueFirst", "ReceiptQueueNext", "ReceiptQueueReload" },
                        controls.Select(AutomationProperties.GetAutomationId).Order());
                    Assert.All(controls, b => Assert.InRange(b.Bounds.Height, 48, 80));

                    Tap(window, "ReceiptQueueNext");
                    await Ready(() => Find<Button>(window, "ReceiptQueueReload").IsEnabled);
                    Assert.Single(items.Items);
                    Assert.DoesNotContain(firstId.ToString(), VisibleRows());
                    Tap(window, "ReceiptQueueFirst");
                    await Ready(() => Find<Button>(window, "ReceiptQueueReload").IsEnabled);
                    Assert.Contains(firstId.ToString(), VisibleRows());

                    Task interruptedRead;
                    using (var locked = sqlite.CreateCommand())
                    {
                        locked.CommandText = "BEGIN EXCLUSIVE;";
                        locked.ExecuteNonQuery();
                        try
                        {
                            Tap(window, "ReceiptQueueReload"); // Background SQLite read cannot complete yet.
                            interruptedRead = window.WaitForReceiptQueueIdleAsync();
                            Assert.Empty(items.Items);
                            Tap(window, "SignOut"); // Real local sign-out invalidates the first request.
                            Assert.Empty(items.Items);
                        }
                        finally
                        {
                            locked.CommandText = "ROLLBACK;";
                            locked.ExecuteNonQuery();
                        }
                    }

                    await Ready(() => window.FindControl<UserControl>("SignInPanel")!.IsEnabled);
                    using var beta = SyntheticSession("beta", "cashier");
                    Enter(beta);
                    Tap(window, Find<TabItem>(window, "RegisterReceiptQueueTab"));
                    await Ready(() => Find<Button>(window, "ReceiptQueueReload").IsEnabled);
                    await interruptedRead.WaitAsync(limit.Token);
                    Update(window);
                    Assert.Single(items.Items);
                    Assert.Contains(otherId.ToString(), VisibleRows());
                    Assert.DoesNotContain(firstId.ToString(), VisibleRows());
                    Assert.DoesNotContain(legacyId.ToString(), VisibleRows());
                    Assert.Contains("отклонил права", VisibleRows());

                    Tap(window, Find<TabItem>(window, "RegisterCheckoutTab"));
                    using var manager = SyntheticSession("alpha", "manager");
                    Enter(manager);
                    Tap(window, Find<TabItem>(window, "RegisterReceiptQueueTab"));
                    await Ready(() => Find<TextBlock>(window, "ReceiptQueueStatus").Text?.Contains("сеансе кассира") == true);
                    Assert.Empty(items.Items);
                    Assert.False(Find<Button>(window, "ReceiptQueueReload").IsEnabled);
                    Assert.Equal(0, network.Count);
                    Assert.Equal(checksum, Snapshot());

                    void Enter(RegisterSession session)
                    {
                        typeof(StockWindow).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, session);
                        typeof(StockWindow).GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, cache);
                        window.FindControl<UserControl>("SignInPanel")!.IsVisible = false;
                        window.FindControl<Grid>("StockPanel")!.IsVisible = true;
                        Update(window);
                    }

                    string VisibleRows() => string.Join("\n", items.Items.Select(item => item?.ToString()));

                    async Task Ready(Func<bool> valid)
                    {
                        for (var i = 0; i < 250; i++)
                        {
                            Update(window);
                            if (valid()) return;
                            await Task.Delay(10, limit.Token);
                        }
                        Assert.True(valid(), "The receipt queue did not reach the expected visible state.");
                    }
                }
                finally
                {
                    window.Close();
                    // Windows does not unlink the SQLite file until the cancelled
                    // operation actually returns and disposes its own connection.
                    await window.WaitForReceiptQueueIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                return true;
            }, limit.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", envData);
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", envKey);
            sqlite.Dispose();
            Directory.Delete(scratch, recursive: true);
        }

        RegisterSession SyntheticSession(string actor, string role)
        {
            var fixture = new Session
            {
                User = new User { Id = actor, Roles = { role } },
                OfflineTicket = new RegisterOfflineTicket { Token = new string('a', 64), IssuedAtUnixSeconds = now, ExpiresAtUnixSeconds = now + 90 }
            };
            var channel = GrpcChannel.ForAddress(origin, new GrpcChannelOptions { HttpHandler = network, DisposeHttpClient = false });
            return (RegisterSession)typeof(RegisterSession).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke([channel, origin, fixture, Guid.Empty, null, role == "manager"]);
        }

        void Add(Guid receipt, string server, string cashier, StatusCode? rejected, DateTimeOffset? created, bool fiscalized)
        {
            using var sql = sqlite.CreateCommand();
            sql.CommandText = """
                INSERT INTO cash_sale(receipt_id, server, cashier_id, receipt, event, last_rejection, queue_created_at_utc_ms)
                VALUES ($id, $server, $cashier, CAST('secret@example.test/mark/phone/amount' AS BLOB), X'FF', $rejection, $created);
                INSERT INTO cash_sale_fiscal(receipt_id, confirmation) VALUES ($id, $fiscal);
                """;
            sql.Parameters.AddWithValue("$id", receipt.ToString());
            sql.Parameters.AddWithValue("$server", server);
            sql.Parameters.AddWithValue("$cashier", cashier);
            sql.Parameters.AddWithValue("$rejection", rejected.HasValue ? (object)(int)rejected : DBNull.Value);
            sql.Parameters.AddWithValue("$created", (object?)created?.ToUnixTimeMilliseconds() ?? DBNull.Value);
            sql.Parameters.AddWithValue("$fiscal", fiscalized ? (object)new byte[] { 0xFE } : DBNull.Value);
            sql.ExecuteNonQuery();
        }

        string Snapshot()
        {
            using var sql = sqlite.CreateCommand();
            sql.CommandText = """
                SELECT group_concat(sequence || ':' || receipt_id || ':' || hex(receipt) || ':' || hex(event) ||
                    ':' || coalesce(last_rejection, -1) || ':' || coalesce(journal_sequence, -1), '|')
                FROM (SELECT * FROM cash_sale ORDER BY sequence);
                """;
            return (string)sql.ExecuteScalar()!;
        }
    }

    private sealed class QueueNoNetwork : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            throw new InvalidOperationException("The read-only fixture must not call any endpoint.");
        }
    }
}
