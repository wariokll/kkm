using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Pricing;

namespace Retail.Register;

public sealed record CashReceipt(Guid Id, Guid RegisterId, string Origin, string CatalogEpoch,
    string WarehouseId, string PriceTypeId, string CashierId, string CashierLogin, DateTimeOffset CreatedAt,
    BasketLine[] Lines, long TotalKopecks, long VatKopecks, long CashReceivedKopecks, long ChangeKopecks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ShiftId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalReceiptId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BasketBonusCard? BonusCard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? BonusReservationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? TerminalOperationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalTerminalOperationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CashEgaisSale? EgaisSale = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? EgaisTerminalOperationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CashMarkingAuthorization? Marking = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgeCheck? AgeVerification = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IncludeCashPricing = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IncludeAgeEvidenceInSync = false)
{
    [JsonIgnore]
    public long BonusPaymentKopecks => Lines.Sum(line => line.BonusPaymentKopecks);

    [JsonIgnore]
    public long CardTotalKopecks => TerminalOperationId.HasValue ? TotalKopecks : 0;

    [JsonIgnore]
    public long CashTotalKopecks => TotalKopecks - BonusPaymentKopecks - CardTotalKopecks;

    public SubmitRegisterSaleRequest ToSaleRequest(FiscalSaleConfirmation? markingFiscal = null)
    {
        if (OriginalReceiptId is not null)
        {
            throw new InvalidOperationException("The receipt is a return.");
        }

        var request = new SubmitRegisterSaleRequest
        {
            ReceiptId = Id.ToString(), RegisterId = RegisterId.ToString(), WarehouseId = WarehouseId, CacheEpoch = CatalogEpoch
        };
        request.Lines.AddRange(Lines.Select(line => new SaleLine
        {
            ProductId = line.Product.Id, QuantityMilli = line.QuantityMilli
        }));
        if (BonusCard is { } bonus)
        {
            request.CustomerId = bonus.CustomerId;
            request.BonusCard = new RegisterBonusCard
            {
                CardId = bonus.CardId, ProgramId = bonus.ProgramId,
                ReservationId = BonusReservationId?.ToString() ?? "", PaymentKopecks = BonusPaymentKopecks
            };
        }
        if (TerminalOperationId is { } operation)
        {
            request.CardPayment = new RegisterCardPayment { OperationId = operation.ToString(), AmountKopecks = CardTotalKopecks };
        }
        if (EgaisSale is { } egais)
        {
            request.EgaisConfirmation = new RegisterEgaisFiscalConfirmation
            {
                ReservationId = egais.ReservationId.ToString(), FiscalRegisterNumber = egais.FiscalDocument.RegisterNumber,
                FiscalShiftNumber = egais.FiscalDocument.ShiftNumber, FiscalDocumentNumber = egais.FiscalDocument.DocumentNumber
            };
            request.EgaisConfirmation.Marks.AddRange(Lines.SelectMany(line => (line.EgaisMarks ?? [])
                .Select(code => new EgaisMarkScan { Code = code, ProductId = line.Product.Id })));
        }
        if (Marking is { } marking && markingFiscal is not null)
        {
            if (markingFiscal.ReceiptId != Id || markingFiscal.DeviceId != marking.DeviceId
                || markingFiscal.ShiftId is not { } markedShift || markedShift != ShiftId || markingFiscal.DocumentNumber <= 0)
            {
                throw new InvalidDataException("Fiscal confirmation does not match the marking authorization.");
            }
            request.MarkingConfirmation = new RegisterMarkedFiscalConfirmation
            {
                AuthorizationId = marking.Id.ToString(), FiscalDeviceId = markingFiscal.DeviceId.ToString(),
                FiscalShiftId = markedShift.ToString(), FiscalDocumentNumber = markingFiscal.DocumentNumber,
                ConfirmedAtUnixMilliseconds = markingFiscal.ConfirmedAt.ToUnixTimeMilliseconds()
            };
            foreach (var line in Lines)
            {
                request.MarkingConfirmation.Marks.AddRange((line.MarkingCodes ?? []).Select(mark => new RegisterMarkingEvidence
                {
                    Scan = new RegisterMarkingCode { ProductId = line.Product.Id, DataMatrix = mark.Code },
                    ProductGroup = mark.ProductGroup, RequestId = mark.RequestId,
                    RequestTimestampMilliseconds = mark.CheckedAtUnixMilliseconds
                }));
            }
        }
        if (IncludeCashPricing || EgaisSale is not null || BonusCard is not null || TerminalOperationId.HasValue
            || Lines.Any(line => line.MarkingCodes is { Count: > 0 } || line.Price.DiscountBasisPoints > 0))
        {
            request.Pricing = new RegisterSalePricing { PriceTypeId = PriceTypeId };
            request.Pricing.Lines.AddRange(Lines.Select(line => new RegisterSaleLinePricing
            {
                ProductId = line.Product.Id, PriceId = line.Price.Id, VatRateBasisPoints = line.Price.VatRateBasisPoints,
                TotalKopecks = line.TotalKopecks, VatKopecks = line.VatKopecks, DiscountKopecks = line.DiscountKopecks,
                BonusPaymentKopecks = EgaisSale is null ? 0 : line.BonusPaymentKopecks
            }));
        }
        if (IncludeAgeEvidenceInSync)
        {
            if (AgeVerification is not { Decision: AgeDecision.Adult } age || age.AttemptId == Guid.Empty
                || age.ReceiptId != Id || !string.Equals(age.CashierId, CashierId, StringComparison.Ordinal)
                || age.CheckedAt > CreatedAt)
            {
                throw new InvalidDataException("Age evidence does not belong to this approved sale.");
            }
            request.AgeEvidence = new RegisterAgeEvidence
            {
                AttemptId = age.AttemptId.ToString(),
                CheckedAtUnixMs = age.CheckedAt.ToUnixTimeMilliseconds(),
                Method = age.Method switch
                {
                    AgeMethod.Document => RegisterAgeMethod.Document,
                    AgeMethod.Max => RegisterAgeMethod.Max,
                    AgeMethod.MaxEmulator => RegisterAgeMethod.MaxEmulator,
                    _ => throw new InvalidDataException("Unrecognized age check method.")
                }
            };
        }
        return request;
    }

    public SubmitRegisterReturnRequest ToReturnRequest(string? approvalId = null, FiscalSaleConfirmation? markingFiscal = null)
    {
        var original = OriginalReceiptId ?? throw new InvalidOperationException("The receipt is a sale.");
        var request = new SubmitRegisterReturnRequest
        {
            ReceiptId = Id.ToString(), RegisterId = RegisterId.ToString(), OriginalReceiptId = original.ToString(),
            CacheEpoch = CatalogEpoch
        };
        request.Lines.AddRange(Lines.Select(line => new SaleLine
        {
            ProductId = line.Product.Id, QuantityMilli = line.QuantityMilli
        }));
        CashReturnPricing.WriteMarkingCodes(request, Lines);
        if (markingFiscal is { } fiscal)
        {
            if (Marking is not { } authorization || fiscal.ReceiptId != Id || fiscal.OriginalReceiptId != original
                || fiscal.DeviceId != authorization.DeviceId || fiscal.ShiftId is not { } shift || shift != ShiftId
                || fiscal.DocumentNumber <= 0)
            {
                throw new InvalidDataException("Fiscal confirmation does not match the marked return.");
            }
            request.MarkingFiscal = new RegisterMarkedReturnFiscal
            {
                FiscalDeviceId = fiscal.DeviceId.ToString(), FiscalShiftId = shift.ToString(),
                FiscalDocumentNumber = fiscal.DocumentNumber
            };
        }
        if (approvalId is not null)
        {
            request.ApprovalId = approvalId;
            CashReturnPricing.WriteAmounts(request, Lines);
        }
        if (OriginalTerminalOperationId is { } originalPayment)
        {
            request.CardRefund = CashReturnPricing.CardRefund(Id, originalPayment, TotalKopecks);
            request.EgaisTerminalOperationId = EgaisTerminalOperationId?.ToString() ?? "";
        }
        if (EgaisSale is { } egais)
        {
            request.EgaisConfirmation = new RegisterEgaisReturnConfirmation
            {
                FiscalRegisterNumber = egais.FiscalDocument.RegisterNumber, FiscalShiftNumber = egais.FiscalDocument.ShiftNumber,
                FiscalDocumentNumber = egais.FiscalDocument.DocumentNumber
            };
            request.EgaisConfirmation.Marks.AddRange(Lines.SelectMany(line => (line.EgaisMarks ?? [])
                .Select(code => new EgaisMarkScan { Code = code, ProductId = line.Product.Id }))
                .OrderBy(mark => mark.Code, StringComparer.Ordinal));
        }
        return request;
    }
}

public enum CashPaymentError
{
    EmptyBasket,
    InsufficientCash,
    CatalogChanged,
    ReceiptConflict,
    InvalidContext,
    HeldBasketChanged,
    InvalidBonusPayment,
    InsufficientBonusBalance,
    BonusPaymentPending,
    CardPaymentPending,
    InvalidCardPayment,
    EgaisVerificationRequired,
    EgaisMissingMarks,
    EgaisRejected,
    EgaisPaymentPending,
    EgaisOutcomeUnknown,
    EgaisDeviceBusy,
    EgaisCancellationUnavailable,
    MarkingVerificationRequired,
    MarkingCashOnly,
    MarkedReceiptCancelled,
    AgeVerificationRequired
}

public sealed class CashPaymentException(CashPaymentError error) : Exception(error.ToString())
{
    public CashPaymentError Error { get; } = error;
}

public sealed record CashQueueStatus(int Pending, Guid? BlockedReceipt, StatusCode? Rejection, int AwaitingFiscalization = 0);

internal sealed record CashQueueEvent(long Sequence, string ReceiptId, string CashierId, byte[] Payload,
    bool IsReturn, bool Fiscalized, byte[]? Checksum, RegisterReceiptProof? Proof);

public sealed partial class StockCache
{
    private static void InitializeCashSales(SqliteCommand schema)
    {
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS cash_register (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1), id TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cash_sale (
                sequence INTEGER PRIMARY KEY,
                receipt_id TEXT NOT NULL UNIQUE,
                server TEXT NOT NULL,
                cashier_id TEXT NOT NULL,
                receipt BLOB NOT NULL,
                event BLOB NOT NULL,
                journal_sequence INTEGER CHECK (journal_sequence > 0),
                last_rejection INTEGER
            );
            CREATE INDEX IF NOT EXISTS cash_sale_pending
                ON cash_sale(server, cashier_id, sequence) WHERE journal_sequence IS NULL;
            CREATE TABLE IF NOT EXISTS cash_sale_fiscal (
                receipt_id TEXT PRIMARY KEY NOT NULL REFERENCES cash_sale(receipt_id),
                confirmation BLOB
            );
            CREATE INDEX IF NOT EXISTS cash_fiscal_awaiting
                ON cash_sale_fiscal(receipt_id) WHERE confirmation IS NULL;
            CREATE TABLE IF NOT EXISTS cash_receipt_proof (
                receipt_id TEXT PRIMARY KEY NOT NULL REFERENCES cash_sale(receipt_id),
                key_id TEXT NOT NULL, signature BLOB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS cash_register_pending
                ON cash_sale(server, sequence) WHERE journal_sequence IS NULL;
            CREATE TABLE IF NOT EXISTS pending_cash_return_approval (
                receipt_id TEXT PRIMARY KEY NOT NULL,
                server TEXT NOT NULL, cashier_id TEXT NOT NULL, original_id TEXT NOT NULL,
                manager_id TEXT NOT NULL, manager_login TEXT NOT NULL, request BLOB NOT NULL,
                UNIQUE (server, cashier_id), UNIQUE (server, original_id)
            );
            CREATE TABLE IF NOT EXISTS pending_marking_cash_sale (
                receipt_id TEXT PRIMARY KEY NOT NULL,
                shift_id TEXT NOT NULL,
                intent BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cash_marked_cancellation (
                receipt_id TEXT PRIMARY KEY NOT NULL,
                server TEXT NOT NULL,
                cashier_id TEXT NOT NULL,
                shift_id TEXT NOT NULL,
                request BLOB NOT NULL,
                completed INTEGER NOT NULL DEFAULT 0 CHECK (completed IN (0, 1))
            );
            """;
        schema.ExecuteNonQuery();
    }

    public Task<CashReceipt> SaveCashSaleAsync(SaleBasket basket, string warehouseId, User cashier, long cashReceivedKopecks,
        IFiscalShiftDevice device, CancellationToken token) =>
        SaveCashSaleCoreAsync(basket, warehouseId, cashier, cashReceivedKopecks, device, null, 0, token);

    internal async Task<CashReceipt> SaveCashSaleCoreAsync(SaleBasket basket, string warehouseId, User cashier,
        long cashReceivedKopecks, IFiscalShiftDevice device, RegisterSession? session, long bonusPaymentKopecks, CancellationToken token)
    {
        RequireSaleContext(basket, warehouseId, cashier);

        var total = basket.TotalKopecks;
        if (bonusPaymentKopecks < 0 || bonusPaymentKopecks > total
            || bonusPaymentKopecks != 0 && (basket.BonusCard is null || session is null || session.IsOffline || session.Origin != basket.Origin))
        {
            throw new CashPaymentException(CashPaymentError.InvalidBonusPayment);
        }
        var cashTotal = total - bonusPaymentKopecks;
        if (cashReceivedKopecks < cashTotal)
        {
            throw new CashPaymentException(CashPaymentError.InsufficientCash);
        }

        token.ThrowIfCancellationRequested();
        var bonusReservation = bonusPaymentKopecks == 0 ? (Guid?)null : PrepareBonusPayment(basket, cashier.Id, bonusPaymentKopecks);
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var pendingCard = CashSaleCommand(connection, transaction, "SELECT 1 FROM pending_card_sale WHERE receipt_id = $id;",
            ("$id", basket.ReceiptId.ToString()));
        if (pendingCard.ExecuteScalar() is not null)
        {
            throw new CashPaymentException(CashPaymentError.CardPaymentPending);
        }
        var existing = ReadCashReceipt(connection, transaction, basket.ReceiptId);
        var ageCheck = existing?.AgeVerification;
        if (existing is null)
        {
            RequireNoPendingEgaisPayment(connection, transaction);
            ageCheck = RequireCurrentSaleCatalog(connection, transaction, basket, cashier.Id);
        }
        Guid? shiftId = existing is null
            ? (await device.GetOpenShiftForPaymentAsync(token).ConfigureAwait(false)
                ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift)).Id
            : existing.ShiftId;
        var registerId = ReadRegisterId(connection, transaction);
        var lines = AllocateBonusPayment(basket.Lines, total, bonusPaymentKopecks);
        var receipt = new CashReceipt(basket.ReceiptId, registerId, basket.Origin, basket.CatalogEpoch,
            warehouseId, basket.PriceTypeId, cashier.Id, cashier.Login, existing?.CreatedAt ?? DateTimeOffset.UtcNow,
            lines, total, basket.VatKopecks, cashReceivedKopecks, cashReceivedKopecks - cashTotal, shiftId,
            BonusCard: basket.BonusCard, BonusReservationId: bonusReservation, AgeVerification: ageCheck,
            IncludeCashPricing: existing?.IncludeCashPricing ?? true,
            IncludeAgeEvidenceInSync: existing?.IncludeAgeEvidenceInSync ?? (ageCheck is not null));
        var json = JsonSerializer.SerializeToUtf8Bytes(receipt);

        if (existing is not null)
        {
            if (!json.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(existing)))
            {
                throw new CashPaymentException(CashPaymentError.ReceiptConflict);
            }

            transaction.Commit();
            return existing;
        }

        MarkHeldBasketPaid(connection, transaction, basket);
        await ConfirmBonusPaymentAsync(connection, transaction, receipt, session, token).ConfigureAwait(false);
        WriteCashReceipt(connection, transaction, receipt, json, session: session);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return receipt;
    }

    private static void RequireSaleContext(SaleBasket basket, string warehouseId, User cashier)
    {
        if (basket.Lines.Count == 0)
        {
            throw new CashPaymentException(CashPaymentError.EmptyBasket);
        }
        if (!Guid.TryParseExact(warehouseId, "D", out _) || !Guid.TryParseExact(cashier.Id, "D", out _)
            || !RegisterSession.CanUseRegister(cashier) || basket.WarehouseId is { } bound && bound != warehouseId
            || basket.Held is { } held && (held.CashierId != cashier.Id || held.WarehouseId != warehouseId))
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }
    }

    private AgeCheck? RequireCurrentSaleCatalog(SqliteConnection connection, SqliteTransaction transaction, SaleBasket basket, string cashierId,
        bool permitEgais = false, bool permitMarking = false)
    {
        var catalog = ReadCatalogCursor(connection, transaction, basket.Origin);
        if (!catalog.Ready || !Guid.TryParseExact(basket.CatalogEpoch, "D", out _) || catalog.Epoch != basket.CatalogEpoch)
        {
            throw new CashPaymentException(CashPaymentError.CatalogChanged);
        }
        if (!permitMarking && basket.HasMarkingCodes)
        {
            throw new CashPaymentException(CashPaymentError.MarkingVerificationRequired);
        }
        var restricted = basket.RequiresAgeCheck;
        foreach (var line in basket.Lines)
        {
            var product = ReadCatalogProduct(connection, transaction, basket.Origin, line.Product.Id, byBarcode: false);
            restricted |= product is not null && (SaleBasket.IsAlcohol(product) || IsAgeRestrictedGroup(product.MarkingGroupId));
            if (!permitMarking && product is { MarkingGroupId: > 0 })
            {
                throw new CashPaymentException(CashPaymentError.MarkingVerificationRequired);
            }
            if (!permitEgais && product is { RequiresEgaisMark: true })
            {
                throw new CashPaymentException(CashPaymentError.EgaisVerificationRequired);
            }
        }
        if (!permitMarking && ReadMarkedCashIntent(connection, transaction, basket.ReceiptId) is not null)
        {
            throw new CashPaymentException(CashPaymentError.MarkingVerificationRequired);
        }
        if (!restricted)
        {
            return null;
        }
        return basket.RequireAgeCheck(ReadAgeCheck(connection, transaction, basket.Origin, basket.ReceiptId),
            cashierId, restricted, DateTimeOffset.UtcNow);
    }

    private static BasketLine[] AllocateBonusPayment(IReadOnlyCollection<BasketLine> lines, long total, long bonus,
        IReadOnlySet<string>? eligible = null)
    {
        var result = lines.ToArray();
        if (bonus == 0)
        {
            return result;
        }

        long previous = 0;
        for (var index = 0; index < result.Length; index++)
        {
            var line = result[index];
            if (eligible is not null && !eligible.Contains(line.Product.Id))
            {
                continue;
            }
            result[index] = line with { BonusPaymentKopecks = RegisterLinePricing.AllocateBonus(bonus, previous, line.TotalKopecks, total) };
            previous += line.TotalKopecks;
        }
        return result;
    }

    private static void WriteCashReceipt(SqliteConnection connection, SqliteTransaction transaction, CashReceipt receipt, byte[] json,
        string? approvalId = null, RegisterSession? session = null, RegisterReceiptProof? pendingProof = null)
    {
        var payload = receipt.OriginalReceiptId.HasValue
            ? receipt.ToReturnRequest(approvalId).ToByteArray() : receipt.ToSaleRequest().ToByteArray();
        using var save = CashSaleCommand(connection, transaction, """
            INSERT INTO cash_sale(receipt_id, server, cashier_id, receipt, event, return_of, event_sha256, queue_created_at_utc_ms)
            VALUES ($id, $server, $cashier, $receipt, $event, $original, $checksum, $created);
            """, ("$id", receipt.Id.ToString()), ("$server", receipt.Origin), ("$cashier", receipt.CashierId),
            ("$receipt", json), ("$event", payload), ("$original", (object?)receipt.OriginalReceiptId?.ToString() ?? DBNull.Value),
            ("$checksum", SHA256.HashData(payload)), ("$created", receipt.CreatedAt.ToUnixTimeMilliseconds()));
        save.ExecuteNonQuery();
        SaveCashReceiptProof(connection, transaction, receipt.Id, pendingProof ?? session?.SignReceipt(receipt, payload));
        using var fiscal = CashSaleCommand(connection, transaction,
            "INSERT INTO cash_sale_fiscal(receipt_id, shift_id) VALUES ($id, $shift);",
            ("$id", receipt.Id.ToString()), ("$shift", receipt.ShiftId!.Value.ToString()));
        fiscal.ExecuteNonQuery();
    }

    private static void SaveCashReceiptProof(SqliteConnection connection, SqliteTransaction transaction, Guid id, RegisterReceiptProof? proof)
    {
        if (proof is not null)
        {
            using var save = CashSaleCommand(connection, transaction, """
                INSERT INTO cash_receipt_proof(receipt_id, key_id, signature) VALUES ($id, $key, $signature);
                """, ("$id", id.ToString()), ("$key", proof.KeyId), ("$signature", proof.Signature));
            save.ExecuteNonQuery();
        }
    }

    public CashReceipt? FindCashReceipt(Guid id)
    {
        using var connection = Open();
        return ReadCashReceipt(connection, null, id);
    }

    public CashQueueStatus ReadCashQueue(string server, string cashierId)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT COUNT(*) OVER (), sale.receipt_id, sale.last_rejection,
                COUNT(CASE WHEN fiscal.receipt_id IS NOT NULL AND fiscal.confirmation IS NULL THEN 1 END) OVER ()
            FROM cash_sale AS sale
            LEFT JOIN cash_sale_fiscal AS fiscal ON fiscal.receipt_id = sale.receipt_id
            WHERE sale.server = $server AND sale.cashier_id = $cashier AND sale.journal_sequence IS NULL
                AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
                AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
            ORDER BY sale.sequence LIMIT 1;
            """, ("$server", server), ("$cashier", cashierId));
        using var row = query.ExecuteReader();
        if (!row.Read())
        {
            return new CashQueueStatus(0, null, null);
        }

        return row.IsDBNull(2) ? new CashQueueStatus(row.GetInt32(0), null, null, row.GetInt32(3))
            : new CashQueueStatus(row.GetInt32(0), Guid.Parse(row.GetString(1)), (StatusCode)row.GetInt32(2), row.GetInt32(3));
    }

    public long CountOtherRejectedCashSales(string server, string cashierId)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT COUNT(*) FROM cash_sale
            WHERE server = $server AND cashier_id <> $cashier
                AND journal_sequence IS NULL AND last_rejection IS NOT NULL;
            """, ("$server", server), ("$cashier", cashierId));
        return (long)query.ExecuteScalar()!;
    }

    internal IReadOnlyList<CashQueueEvent> ReadPendingCashSales(string server, string cashierId, bool includeOtherCashiers, long after)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT sale.sequence, sale.receipt_id, sale.cashier_id, sale.event, sale.return_of IS NOT NULL,
                fiscal.receipt_id IS NULL OR fiscal.confirmation IS NOT NULL, sale.event_sha256, proof.key_id, proof.signature
            FROM cash_sale AS sale
            LEFT JOIN cash_sale_fiscal AS fiscal ON fiscal.receipt_id = sale.receipt_id
            LEFT JOIN cash_receipt_proof AS proof ON proof.receipt_id = sale.receipt_id
            WHERE sale.server = $server AND (sale.cashier_id = $cashier OR $relay)
              AND sale.journal_sequence IS NULL AND sale.sequence > $after
              AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
              AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation cancelled WHERE cancelled.receipt_id = sale.receipt_id)
            ORDER BY sale.sequence LIMIT 50;
            """, ("$server", server), ("$cashier", cashierId), ("$relay", includeOtherCashiers), ("$after", after));
        using var rows = query.ExecuteReader();
        var events = new List<CashQueueEvent>();
        while (rows.Read())
        {
            events.Add(new CashQueueEvent(rows.GetInt64(0), rows.GetString(1), rows.GetString(2),
                rows.GetFieldValue<byte[]>(3), rows.GetBoolean(4), rows.GetBoolean(5),
                rows.IsDBNull(6) ? null : rows.GetFieldValue<byte[]>(6),
                rows.IsDBNull(7) ? null : new RegisterReceiptProof(rows.GetString(7), rows.GetFieldValue<byte[]>(8))));
        }

        return events;
    }

    internal void AcknowledgeCashSale(string receiptId, long sequence, long? bonusDelta)
    {
        using var connection = Open();
        using var update = CashSaleCommand(connection, null, """
            UPDATE cash_sale SET journal_sequence = $sequence, bonus_delta_kopecks = $bonus, last_rejection = NULL
            WHERE receipt_id = $id AND (journal_sequence IS NULL OR (journal_sequence = $sequence AND bonus_delta_kopecks IS $bonus));
            """, ("$id", receiptId), ("$sequence", sequence), ("$bonus", (object?)bonusDelta ?? DBNull.Value));
        if (update.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("Cash receipt acknowledgement conflicts with the stored journal position.");
        }
    }

    internal void RejectCashSale(string receiptId, StatusCode reason)
    {
        using var connection = Open();
        using var update = CashSaleCommand(connection, null, """
            UPDATE cash_sale SET last_rejection = $reason WHERE receipt_id = $id AND journal_sequence IS NULL;
            """, ("$id", receiptId), ("$reason", (int)reason));
        update.ExecuteNonQuery();
    }

    private static Guid ReadRegisterId(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var lookup = CashSaleCommand(connection, transaction, "SELECT id FROM cash_register WHERE singleton = 1;");
        if (lookup.ExecuteScalar() is string existing)
        {
            return Guid.Parse(existing);
        }

        var id = Guid.CreateVersion7();
        using var save = CashSaleCommand(connection, transaction,
            "INSERT INTO cash_register(singleton, id) VALUES (1, $id);", ("$id", id.ToString()));
        save.ExecuteNonQuery();
        return id;
    }

    private static CashReceipt? ReadCashReceipt(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var query = CashSaleCommand(connection, transaction, "SELECT receipt FROM cash_sale WHERE receipt_id = $id;",
            ("$id", id.ToString()));
        return query.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<CashReceipt>(data) : null;
    }

    private static SqliteCommand CashSaleCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
