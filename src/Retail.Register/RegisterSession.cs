using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Sync;

namespace Retail.Register;

public sealed partial class RegisterSession : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly Stock.StockClient _stock;
    private readonly Accounts.AccountsClient _accounts;
    private readonly Loyalty.LoyaltyClient _loyalty;
    private readonly Guid _registerId;
    private readonly RegisterOfflineTicket? _offlineTicket;
    private readonly bool _pinManager;
    private readonly DateTimeOffset _onlineUntil = DateTimeOffset.UtcNow.AddHours(8);
    private Metadata? _headers;
    private readonly SemaphoreSlim _bonusCheckout = new(1, 1);
    private bool _syncChecksums;

    private RegisterSession(GrpcChannel channel, string origin, Session session, Guid registerId = default, byte[]? receiptKey = null, bool pinManager = false)
    {
        _channel = channel;
        _stock = new Stock.StockClient(channel);
        _accounts = new Accounts.AccountsClient(channel);
        _loyalty = new Loyalty.LoyaltyClient(channel);
        _registerId = registerId;
        _offlineTicket = session.OfflineTicket;
        _receiptKey = receiptKey;
        _receiptKeyId = session.RegisterReceiptKeyId.Length > 0 ? session.RegisterReceiptKeyId : session.OfflineTicket?.ReceiptKeyId;
        _pinManager = pinManager;
        Origin = origin;
        User = session.User;
        _syncChecksums = session.SyncChecksumVersion >= 1;
        IsOffline = session.Token.Length == 0;
        if (!IsOffline)
        {
            _headers = AuthHeaders(session.Token);
        }
    }

    public string Origin { get; }
    public User User { get; private set; }
    public bool IsOffline { get; private set; }
    public bool CanWorkOffline => !_pinManager && (_offlineTicket is null
        ? _headers is not null && DateTimeOffset.UtcNow < _onlineUntil
        : StockCache.IsValidOfflineTicket(_offlineTicket, DateTimeOffset.UtcNow));

    public static bool CanUseRegister(User user) => user.Roles.Contains("admin") || user.Roles.Contains("cashier");

    public static Task<RegisterSession> SignInAsync(string address, string login, string password,
        CancellationToken token) => SignInCoreAsync(address, login, password, null, token);

    public static Task<RegisterSession> SignInRegisterAsync(string address, string login, string password,
        StockCache cache, CancellationToken token) => SignInCoreAsync(address, login, password, cache, token);

    internal static async Task<RegisterSession> SignInCoreAsync(string address, string login, string password,
        StockCache? cache, CancellationToken token, HttpMessageHandler? transport = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length != 0
            || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/"
            || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback))
        {
            throw new ArgumentException("Укажите адрес HTTPS или локальный адрес HTTP.");
        }

        var origin = endpoint.GetLeftPart(UriPartial.Authority);
        var register = cache?.GetRegisterId() ?? Guid.Empty;
        var channel = transport is null ? GrpcChannel.ForAddress(origin)
            : GrpcChannel.ForAddress(origin, new GrpcChannelOptions { HttpHandler = transport });
        try
        {
            using var loginKey = cache is null ? null : ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var access = new Accounts.AccountsClient(channel);
            Session session;
            try
            {
                session = await access.LoginAsync(new LoginRequest
                {
                    Login = login, Password = password, RegisterId = cache is null ? "" : register.ToString(),
                    RegisterReceiptPublicKey = loginKey is null ? ByteString.Empty : ByteString.CopyFrom(loginKey.ExportSubjectPublicKeyInfo())
                }, deadline: cache is null ? null : ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);
            }
            catch (RpcException problem) when (cache is not null && IsConnectionFailure(problem) && !token.IsCancellationRequested)
            {
                var remembered = login.Length is >= 3 and <= 48 && password.Length is >= 12 and <= 128
                    ? cache.ReadRegisterAccess(origin, register, login.ToLowerInvariant(), password, DateTimeOffset.UtcNow) : null;
                if (remembered is null)
                {
                    throw new OfflineRegisterAccessException();
                }

                token.ThrowIfCancellationRequested();
                var offline = new Session { User = remembered.User, OfflineTicket = remembered.OfflineTicket };
                return new RegisterSession(channel, origin, offline, register,
                    remembered.ReceiptPrivateKey.IsEmpty ? null : remembered.ReceiptPrivateKey.ToByteArray());
            }

            byte[]? receiptKey = null;
            if (cache is not null)
            {
                if (session.OfflineTicket is { } ticket && CanUseRegister(session.User))
                {
                    receiptKey = Guid.TryParseExact(ticket.ReceiptKeyId, "D", out _) ? loginKey!.ExportPkcs8PrivateKey() : null;
                    try
                    {
                        cache.RememberRegisterAccess(origin, register, password, session.User, ticket, receiptKey);
                    }
                    catch
                    {
                        if (receiptKey is not null)
                        {
                            CryptographicOperations.ZeroMemory(receiptKey);
                        }
                        throw;
                    }
                }
                else
                {
                    cache.ForgetRegisterAccess(origin, login);
                }
            }
            return new RegisterSession(channel, origin, session, register, receiptKey);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<Warehouse>> ListWarehousesAsync(CancellationToken token) =>
        (await _stock.ListWarehousesAsync(new ListWarehousesRequest(), Headers,
            deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false)).Warehouses;

    public async Task<User> CreateUserAsync(CreateUserRequest request, CancellationToken token) =>
        await _accounts.CreateUserAsync(request, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);

    public async Task RefreshUserAsync(CancellationToken token)
    {
        if (_headers is null)
        {
            if (!CanWorkOffline)
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "The offline register ticket has expired."));
            }

            var session = await _accounts.ResumeRegisterSessionAsync(new ResumeRegisterSessionRequest
            {
                RegisterId = _registerId.ToString(), Token = _offlineTicket!.Token
            }, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);
            if (session.User?.Id != User.Id || session.Token.Length == 0 || !CanUseRegister(session.User))
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "The server did not confirm the original cashier."));
            }

            _headers = AuthHeaders(session.Token);
            _syncChecksums = session.SyncChecksumVersion >= 1;
            User = session.User;
            IsOffline = false;
            return;
        }

        try
        {
            User = await _accounts.GetCurrentUserAsync(new GetCurrentUserRequest(), Headers,
                deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode == StatusCode.Unimplemented)
        {
            // Older servers only return the roles when opening the session.
        }

        IsOffline = false;
    }

    public void MarkOffline() => IsOffline = true;

    public static bool IsConnectionFailure(RpcException problem) =>
        problem.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded;

    private Metadata Headers => _headers ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Sign in to the server first."));

    private static Metadata AuthHeaders(string token) => new() { { "authorization", "Bearer " + token } };

    private static DateTime ConnectionDeadline() => DateTime.UtcNow.AddSeconds(5);

    public Task<User> FindUserByLoginAsync(string login, CancellationToken token) =>
        _accounts.FindUserByLoginAsync(new FindUserByLoginRequest { Login = login }, Headers,
            cancellationToken: token).ResponseAsync;

    public async Task<User> SetUserRolesAsync(SetUserRolesRequest request, CancellationToken token)
    {
        var saved = await _accounts.SetUserRolesAsync(request, Headers, cancellationToken: token).ResponseAsync
            .ConfigureAwait(false);
        if (saved.Id == User.Id)
        {
            User = saved;
        }

        return saved;
    }

    public Task<SubmitRegisterSaleReply> SubmitSaleAsync(SubmitRegisterSaleRequest receipt, CancellationToken token) =>
        _stock.SubmitRegisterSaleAsync(receipt, Headers, cancellationToken: token).ResponseAsync;

    public Task<SubmitRegisterSaleReply> SubmitReturnAsync(SubmitRegisterReturnRequest receipt, CancellationToken token) =>
        _stock.SubmitRegisterReturnAsync(receipt, Headers, cancellationToken: token).ResponseAsync;

    public Task<RegisterReturnApproval> ApproveReturnAsync(ApproveRegisterReturnRequest request, CancellationToken token) =>
        _stock.ApproveRegisterReturnAsync(request, Headers, cancellationToken: token).ResponseAsync;

    public async Task<BonusCardLookup?> FindBonusCardAsync(StockCache cache, string input, CancellationToken token)
    {
        var code = input.Trim();
        if (code.Length is < 3 or > 64 || !code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw new ArgumentException("Проверьте номер бонусной карты.");
        }

        code = code.ToUpperInvariant();
        if (!IsOffline)
        {
            try
            {
                var card = await _loyalty.GetBonusCardAsync(new GetBonusCardRequest { Code = code }, Headers,
                    deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);
                cache.RememberBonusCard(Origin, card);
                return new BonusCardLookup(card, FromCache: false);
            }
            catch (RpcException problem) when (IsConnectionFailure(problem) && !token.IsCancellationRequested)
            {
                // A cached card carries the selected program version but no server balance.
            }
        }

        return cache.FindCachedBonusCard(Origin, code) is { } cached ? new BonusCardLookup(cached, FromCache: true) : null;
    }

    public async Task<CashReceipt> SaveCashSaleWithBonusAsync(StockCache cache, SaleBasket basket, string warehouse,
        long cashReceived, long bonusPayment, IFiscalShiftDevice device, CancellationToken token)
    {
        await _bonusCheckout.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await cache.SaveCashSaleCoreAsync(basket, warehouse, User, cashReceived, device, this, bonusPayment, token)
                .ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode is StatusCode.InvalidArgument or StatusCode.FailedPrecondition or StatusCode.AlreadyExists)
        {
            try
            {
                await cache.ReleaseAbandonedBonusPaymentsAsync(this, token).ConfigureAwait(false);
            }
            catch (Exception release) when (release is RpcException or OperationCanceledException)
            {
                // The durable intent remains available for the next synchronization.
            }
            throw;
        }
        finally
        {
            _bonusCheckout.Release();
        }
    }

    internal async Task ReserveBonusPaymentAsync(SubmitRegisterSaleRequest request, CancellationToken token)
    {
        var response = await _loyalty.ReserveBonusPaymentAsync(request, Headers, deadline: ConnectionDeadline(),
            cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        if (response.Id != request.BonusCard.ReservationId)
        {
            throw new InvalidDataException("The acknowledgement does not match the bonus reservation.");
        }
    }

    internal async Task ReleaseBonusPaymentAsync(ReleaseBonusPaymentRequest request, CancellationToken token)
    {
        var response = await _loyalty.ReleaseBonusPaymentAsync(request, Headers, deadline: ConnectionDeadline(),
            cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        if (response.Id != request.ReservationId)
        {
            throw new InvalidDataException("The acknowledgement does not match the bonus release.");
        }
    }

    public async Task FlushCashSalesAsync(StockCache cache, CancellationToken token)
    {
        if (!IsOffline)
        {
            await cache.RecoverMarkedCancellationsAsync(this, token).ConfigureAwait(false);
        }
        await _bonusCheckout.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await cache.ReleaseAbandonedBonusPaymentsAsync(this, token).ConfigureAwait(false);
        }
        finally
        {
            _bonusCheckout.Release();
        }

        long after = 0;
        var blockedCashiers = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var events = cache.ReadPendingCashSales(Origin, User.Id, CanRelayReceipts, after);
            if (events.Count == 0)
            {
                return;
            }

            foreach (var request in events)
            {
                token.ThrowIfCancellationRequested();
                after = request.Sequence;
                if (blockedCashiers.Contains(request.CashierId))
                {
                    continue;
                }

                if (!request.Fiscalized || request.CashierId != User.Id && request.Proof is null)
                {
                    blockedCashiers.Add(request.CashierId);
                    continue;
                }

                if (!SyncChecksum.MatchesReceipt(request.Payload, request.Checksum))
                {
                    cache.RejectCashSale(request.ReceiptId, StatusCode.DataLoss);
                    blockedCashiers.Add(request.CashierId);
                    continue;
                }

                SubmitRegisterSaleReply reply;
                try
                {
                    var checksum = request.Checksum!;
                    var requireChecksum = _syncChecksums;
                    var proof = CanRelayReceipts ? request.Proof : null;
                    var headers = Headers;
                    if (requireChecksum || proof is not null)
                    {
                        headers = new Metadata();
                        foreach (var entry in Headers)
                        {
                            headers.Add(entry);
                        }
                        if (requireChecksum)
                        {
                            headers.Add(SyncChecksum.ReceiptHeader, checksum);
                        }
                        if (proof is not null)
                        {
                            headers.Add(RegisterReceiptSignature.KeyHeader, proof.KeyId);
                            headers.Add(RegisterReceiptSignature.SignatureHeader, proof.Signature);
                        }
                    }

                    reply = await ReadVerifiedAsync(
                        () => SendQueuedReceiptAsync(request, headers, token),
                        ack => ack.DocumentId == request.ReceiptId && ack.JournalSequence > 0
                            && (!requireChecksum || ack.ChecksumSha256.Equals(SyncChecksum.ReceiptAcknowledgement(checksum, ack))))
                        .ConfigureAwait(false);
                }
                catch (RpcException problem) when (problem.StatusCode is StatusCode.AlreadyExists or StatusCode.FailedPrecondition
                    or StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.PermissionDenied or StatusCode.DataLoss)
                {
                    cache.RejectCashSale(request.ReceiptId, problem.StatusCode);
                    blockedCashiers.Add(request.CashierId);
                    continue;
                }

                cache.AcknowledgeCashSale(request.ReceiptId, reply.JournalSequence, reply.HasBonusDeltaKopecks ? reply.BonusDeltaKopecks : null);
            }
        }
    }

    private Task<SubmitRegisterSaleReply> SendQueuedReceiptAsync(CashQueueEvent request, Metadata headers, CancellationToken token) =>
        request.IsReturn
            ? _stock.SubmitRegisterReturnAsync(SubmitRegisterReturnRequest.Parser.ParseFrom(request.Payload), headers,
                cancellationToken: token).ResponseAsync
            : _stock.SubmitRegisterSaleAsync(SubmitRegisterSaleRequest.Parser.ParseFrom(request.Payload), headers,
                cancellationToken: token).ResponseAsync;

    public async Task SyncAsync(StockCache cache, string warehouse, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var cursor = cache.ReadCursor(Origin, warehouse);
            var request = new SyncStockRequest
            {
                WarehouseId = warehouse, CacheEpoch = cursor.Epoch, AfterRevision = cursor.Revision, RequireChecksum = _syncChecksums
            };
            var page = await ReadVerifiedAsync(
                () => _stock.SyncStockAsync(request, Headers, cancellationToken: token).ResponseAsync,
                reply => IsValidPage(request.CacheEpoch, request.AfterRevision, reply.CacheEpoch, reply.NextRevision,
                    reply.HasMore, reply.ResetRequired, reply.Items.Count)
                    && (!request.RequireChecksum || reply.ChecksumSha256.Equals(SyncChecksum.Stock(request, reply))))
                .ConfigureAwait(false);
            if (cache.ApplyPage(Origin, warehouse, cursor, page) && !page.HasMore && !page.ResetRequired)
            {
                return;
            }
        }
    }

    public async Task SyncCatalogAsync(StockCache cache, CancellationToken token, int pageSize = 100)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var cursor = cache.ReadCatalogCursor(Origin);
            var request = new SyncCatalogRequest
            {
                CacheEpoch = cursor.Epoch, AfterRevision = cursor.Revision, PageSize = pageSize, RequireChecksum = _syncChecksums
            };
            var page = await ReadVerifiedAsync(
                () => _stock.SyncCatalogAsync(request, Headers, cancellationToken: token).ResponseAsync,
                reply => IsValidPage(request.CacheEpoch, request.AfterRevision, reply.CacheEpoch, reply.NextRevision,
                    reply.HasMore, reply.ResetRequired, reply.Changes.Count)
                    && (!request.RequireChecksum || reply.ChecksumSha256.Equals(SyncChecksum.Catalog(request, reply))))
                .ConfigureAwait(false);
            if (cache.ApplyCatalogPage(Origin, cursor, page) && !page.HasMore && !page.ResetRequired)
            {
                return;
            }
        }
    }

    private static bool IsValidPage(string epoch, long after, string receivedEpoch, long next, bool hasMore, bool reset, int count) =>
        Guid.TryParseExact(receivedEpoch, "D", out _) && (reset ? !hasMore && count == 0 && next == after
            : (epoch.Length == 0 || epoch == receivedEpoch)
                && (count == 0 ? !hasMore && next == after : next > after));

    private static async Task<T> ReadVerifiedAsync<T>(Func<Task<T>> read, Func<T, bool> verify)
    {
        try
        {
            var first = await read().ConfigureAwait(false);
            if (verify(first))
            {
                return first;
            }
        }
        catch (RpcException problem) when (problem.StatusCode == StatusCode.DataLoss)
        {
            // Repeat the same cursor or receipt when the peer detects corruption.
        }

        var result = await read().ConfigureAwait(false);
        return verify(result) ? result : throw new SynchronizationIntegrityException();
    }

    public async Task SignOutAsync(CancellationToken token)
    {
        if (_headers is { } headers)
        {
            await _accounts.LogoutAsync(new LogoutRequest(), headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _channel.Dispose();
        if (_receiptKey is not null)
        {
            CryptographicOperations.ZeroMemory(_receiptKey);
        }
    }
}

public sealed class OfflineRegisterAccessException : Exception;

public sealed class SynchronizationIntegrityException : IOException
{
    public SynchronizationIntegrityException() : base("The synchronization reply could not be verified.") { }
}
