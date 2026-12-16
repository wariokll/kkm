using Microsoft.Data.Sqlite;
using Retail.Access.V1;

namespace Retail.Register;

// Providers handle the opaque scan in memory. Do not retain the scan or identity data in a receipt.
public interface IMaxAgeProvider
{
    Task<AgeDecision> CheckAsync(Guid attemptId, string scan, CancellationToken token);
}

public enum AgeDecision { Unavailable, Adult, Denied, Invalid }
public enum AgeMethod { Document, Max, MaxEmulator }

public sealed class MaxAgeEmulator : IMaxAgeProvider
{
    public Task<AgeDecision> CheckAsync(Guid attemptId, string scan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(scan switch
        {
            "TEST:18+" => AgeDecision.Adult,
            "TEST:MINOR" => AgeDecision.Denied,
            "TEST:OFFLINE" => AgeDecision.Unavailable,
            _ => AgeDecision.Invalid
        });
    }
}

public sealed record AgeCheck(Guid AttemptId, Guid ReceiptId, string CashierId, DateTimeOffset CheckedAt,
    AgeMethod Method, AgeDecision Decision);

public sealed partial class SaleBasket
{
    private Guid? _ageAttempt;
    private long _ageRevision;

    public bool RequiresAgeCheck => _lines.Any(line => line.Product.Alcohol || line.Product.RequiresEgaisMark
        || line.MarkingCodes?.Any(m => _cache.IsAgeRestrictedGroup(m.ProductGroup)) == true);

    private void ResetAgeCheck()
    {
        _ageAttempt = null;
        _ageRevision++;
    }

    private (Guid Id, long Revision) StartAgeCheck(User cashier)
    {
        if (!RequiresAgeCheck || !RegisterSession.CanUseRegister(cashier)
            || !Guid.TryParseExact(cashier.Id, "D", out _) || Held is { } held && held.CashierId != cashier.Id)
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }
        ResetAgeCheck();
        return (Guid.CreateVersion7(), _ageRevision);
    }

    public async Task<AgeCheck> CheckMaxAgeAsync(User cashier, IMaxAgeProvider provider, string scan,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var (id, revision) = StartAgeCheck(cashier);
        var cashierId = cashier.Id;
        var decision = AgeDecision.Invalid;
        if (!string.IsNullOrWhiteSpace(scan) && scan.Length <= 4096)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                decision = await provider.CheckAsync(id, scan, timeout.Token).WaitAsync(timeout.Token);
                if (!Enum.IsDefined(decision))
                {
                    decision = AgeDecision.Invalid;
                }
            }
            catch (Exception problem) when (problem is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
            {
                decision = AgeDecision.Unavailable;
            }
        }
        token.ThrowIfCancellationRequested();
        if (_ageRevision != revision || cashier.Id != cashierId)
        {
            throw new CashPaymentException(CashPaymentError.AgeVerificationRequired);
        }
        return RecordAgeCheck(id, cashierId, provider is MaxAgeEmulator ? AgeMethod.MaxEmulator : AgeMethod.Max, decision);
    }

    public AgeCheck CheckAgeDocument(User cashier, bool adult)
    {
        var (id, _) = StartAgeCheck(cashier);
        return RecordAgeCheck(id, cashier.Id, AgeMethod.Document, adult ? AgeDecision.Adult : AgeDecision.Denied);
    }

    private AgeCheck RecordAgeCheck(Guid id, string cashierId, AgeMethod method, AgeDecision decision)
    {
        var check = _cache.SaveAgeCheck(Origin, ReceiptId, cashierId, id, method, decision);
        _ageAttempt = check.AttemptId;
        return check;
    }

    internal AgeCheck? RequireAgeCheck(AgeCheck? latest, string cashierId, bool restricted, DateTimeOffset now)
    {
        if (!restricted && !RequiresAgeCheck)
        {
            return null;
        }
        if (latest is not { Decision: AgeDecision.Adult } || latest.AttemptId != _ageAttempt
            || latest.CashierId != cashierId || latest.ReceiptId != ReceiptId || latest.CheckedAt > now
            || now - latest.CheckedAt >= TimeSpan.FromMinutes(2))
        {
            throw new CashPaymentException(CashPaymentError.AgeVerificationRequired);
        }
        return latest;
    }
}

public sealed partial class StockCache
{
    private readonly HashSet<int> _ageGroups;
    internal bool IsAgeRestrictedGroup(int id) => _ageGroups.Contains(id);

    private static void InitializeAgeChecks(SqliteCommand schema)
    {
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS cash_age_check (
                sequence INTEGER PRIMARY KEY,
                attempt_id TEXT NOT NULL UNIQUE,
                server TEXT NOT NULL,
                receipt_id TEXT NOT NULL,
                cashier_id TEXT NOT NULL,
                checked_ms INTEGER NOT NULL,
                method TEXT NOT NULL,
                decision TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS cash_age_check_latest ON cash_age_check(server, receipt_id, sequence);
            """;
        schema.ExecuteNonQuery();
    }

    public AgeCheck? LastAgeCheck(string origin, Guid receipt)
    {
        using var connection = Open();
        return ReadAgeCheck(connection, null, origin, receipt);
    }

    private static AgeCheck? ReadAgeCheck(SqliteConnection connection, SqliteTransaction? transaction,
        string origin, Guid receipt)
    {
        using var query = CashSaleCommand(connection, transaction, """
            SELECT attempt_id, cashier_id, checked_ms, method, decision
            FROM cash_age_check WHERE server = $origin AND receipt_id = $receipt ORDER BY sequence DESC LIMIT 1;
            """, ("$origin", origin), ("$receipt", receipt.ToString()));
        using var row = query.ExecuteReader();
        return row.Read() ? new AgeCheck(Guid.Parse(row.GetString(0)), receipt, row.GetString(1),
            DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(2)), Enum.Parse<AgeMethod>(row.GetString(3)),
            Enum.Parse<AgeDecision>(row.GetString(4))) : null;
    }

    internal AgeCheck SaveAgeCheck(string origin, Guid receipt, string cashierId, Guid id, AgeMethod method, AgeDecision decision)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var latest = ReadAgeCheck(connection, transaction, origin, receipt);
        // A refusal is final for this receipt; a malformed scan can only be rescanned.
        if (latest is { Decision: AgeDecision.Denied }
            || latest is { Decision: AgeDecision.Invalid } && method == AgeMethod.Document)
        {
            throw new CashPaymentException(CashPaymentError.AgeVerificationRequired);
        }
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var append = CashSaleCommand(connection, transaction, """
            INSERT INTO cash_age_check(attempt_id, server, receipt_id, cashier_id, checked_ms, method, decision)
            VALUES ($id, $origin, $receipt, $cashier, $time, $method, $decision);
            """, ("$id", id.ToString()), ("$origin", origin), ("$receipt", receipt.ToString()),
            ("$cashier", cashierId), ("$time", time), ("$method", method.ToString()), ("$decision", decision.ToString()));
        append.ExecuteNonQuery();
        transaction.Commit();
        return new AgeCheck(id, receipt, cashierId, DateTimeOffset.FromUnixTimeMilliseconds(time), method, decision);
    }
}
