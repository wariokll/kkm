using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Retail.Access.V1;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = SaltSize + NonceSize + TagSize;
    private const int PasswordIterations = 600_000;

    internal Guid GetRegisterId()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var id = ReadRegisterId(connection, transaction);
        transaction.Commit();
        return id;
    }

    internal void RememberRegisterAccess(string server, Guid register, string password, User user, RegisterOfflineTicket ticket,
        byte[]? receiptKey)
    {
        var login = user.Login.ToLowerInvariant();
        var plaintext = new CachedRegisterAccess
        {
            User = user,
            OfflineTicket = ticket,
            ReceiptPrivateKey = receiptKey is null ? ByteString.Empty : UnsafeByteOperations.UnsafeWrap(receiptKey)
        }.ToByteArray();
        var data = new byte[HeaderSize + plaintext.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0, SaltSize + NonceSize));
        var key = DeriveOfflineKey(password, data);
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(data.AsSpan(SaltSize, NonceSize), plaintext, data.AsSpan(HeaderSize),
                data.AsSpan(SaltSize + NonceSize, TagSize), AccessContext(server, register, login));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        using var connection = Open();
        using var write = CashSaleCommand(connection, null, """
            INSERT INTO register_offline_access(server, login, encrypted_access) VALUES ($server, $login, $access)
            ON CONFLICT(server, login) DO UPDATE SET encrypted_access = excluded.encrypted_access;
            """, ("$server", server), ("$login", login), ("$access", data));
        write.ExecuteNonQuery();
    }

    internal CachedRegisterAccess? ReadRegisterAccess(string server, Guid register, string login, string password, DateTimeOffset now)
    {
        using var connection = Open();
        using var lookup = CashSaleCommand(connection, null, """
            SELECT encrypted_access FROM register_offline_access WHERE server = $server AND login = $login;
            """, ("$server", server), ("$login", login));
        if (lookup.ExecuteScalar() is not byte[] data || data.Length <= HeaderSize)
        {
            return null;
        }

        var key = DeriveOfflineKey(password, data);
        var plaintext = new byte[data.Length - HeaderSize];
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(data.AsSpan(SaltSize, NonceSize), data.AsSpan(HeaderSize),
                data.AsSpan(SaltSize + NonceSize, TagSize), plaintext, AccessContext(server, register, login));
            var session = CachedRegisterAccess.Parser.ParseFrom(plaintext);
            return session.User is { } user && user.Login == login
                && Guid.TryParseExact(user.Id, "D", out _) && RegisterSession.CanUseRegister(user)
                && IsValidOfflineTicket(session.OfflineTicket, now) ? session : null;
        }
        catch (Exception problem) when (problem is CryptographicException or InvalidProtocolBufferException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void ForgetRegisterAccess(string server, string login)
    {
        using var connection = Open();
        using var clear = CashSaleCommand(connection, null, """
            DELETE FROM register_offline_access WHERE server = $server AND login = $login;
            """, ("$server", server), ("$login", login.ToLowerInvariant()));
        clear.ExecuteNonQuery();
    }

    internal static bool IsValidOfflineTicket(RegisterOfflineTicket? ticket, DateTimeOffset time)
    {
        var seconds = time.ToUnixTimeSeconds();
        return ticket is { Token.Length: 64 } && ticket.IssuedAtUnixSeconds > 0
            && ticket.IssuedAtUnixSeconds <= seconds + 120 && seconds < ticket.ExpiresAtUnixSeconds;
    }

    private static byte[] DeriveOfflineKey(string password, byte[] data) =>
        Rfc2898DeriveBytes.Pbkdf2(password, data.AsSpan(0, SaltSize), PasswordIterations, HashAlgorithmName.SHA256, 32);

    private static byte[] AccessContext(string server, Guid register, string login) =>
        Encoding.UTF8.GetBytes($"Retail register offline access v1\n{server}\n{register:D}\n{login}");

    public IReadOnlyList<Warehouse> ReadRegisterWarehouses(string server)
    {
        using var connection = Open();
        using var lookup = CashSaleCommand(connection, null, "SELECT warehouses FROM register_warehouses WHERE server = $server;",
            ("$server", server));
        return lookup.ExecuteScalar() is byte[] data ? ListWarehousesReply.Parser.ParseFrom(data).Warehouses : [];
    }

    public void RememberRegisterWarehouses(string server, IReadOnlyList<Warehouse> warehouses)
    {
        var payload = new ListWarehousesReply { Warehouses = { warehouses } }.ToByteArray();
        using var connection = Open();
        using var update = CashSaleCommand(connection, null, """
            INSERT INTO register_warehouses(server, warehouses) VALUES ($server, $warehouses)
            ON CONFLICT(server) DO UPDATE SET warehouses = excluded.warehouses;
            """, ("$server", server), ("$warehouses", payload));
        update.ExecuteNonQuery();
    }

    public string? ReadSelectedWarehouse(string server)
    {
        using var connection = Open();
        using var lookup = CashSaleCommand(connection, null, "SELECT selected_warehouse FROM register_warehouses WHERE server = $server;",
            ("$server", server));
        return lookup.ExecuteScalar() as string;
    }

    public void RememberSelectedWarehouse(string server, string warehouse)
    {
        using var connection = Open();
        using var update = CashSaleCommand(connection, null, """
            UPDATE register_warehouses SET selected_warehouse = $warehouse WHERE server = $server;
            """, ("$server", server), ("$warehouse", warehouse));
        update.ExecuteNonQuery();
    }
}
