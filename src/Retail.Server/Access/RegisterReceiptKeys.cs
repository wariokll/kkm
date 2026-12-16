using System.Security.Cryptography;
using Npgsql;

namespace Retail.Server.Access;

internal sealed partial class AccountStore
{
    private static async Task InitializeRegisterReceiptKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var check = Command(connection, transaction, "SELECT 1 FROM access_schema WHERE version = 4;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(connection, transaction, """
            ALTER TABLE access_session ADD COLUMN register_id uuid;
            CREATE TABLE access_register_receipt_key (
                id uuid PRIMARY KEY,
                user_id uuid NOT NULL REFERENCES access_user(id) ON DELETE CASCADE,
                register_id uuid NOT NULL,
                public_key bytea NOT NULL
            );
            INSERT INTO access_schema VALUES (4);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static async Task<string> AddRegisterReceiptKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid user, Guid register, byte[] publicKey, CancellationToken token, bool pin = false)
    {
        var id = Guid.CreateVersion7();
        await using var insert = Command(connection, transaction, """
            INSERT INTO access_register_receipt_key (id, user_id, register_id, public_key, from_pin) VALUES ($1, $2, $3, $4, $5);
            """, id, user, register, publicKey, pin);
        await insert.ExecuteNonQueryAsync(token);
        return id.ToString();
    }

    public async Task<Guid?> FindAuthorAsync(Guid register, Guid keyId, byte[] digest, byte[] signature, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var lookup = Command(connection, null, """
            SELECT k.user_id, k.public_key FROM access_register_receipt_key k
            WHERE k.id = $1 AND k.register_id = $2 AND EXISTS (
                SELECT 1 FROM access_user_role r WHERE r.user_id = k.user_id AND (r.role = 'cashier' OR (r.role = 'admin' AND NOT k.from_pin))
            );
            """, keyId, register);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(row.GetFieldValue<byte[]>(1), out _);
        return key.VerifyHash(digest, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation) ? row.GetGuid(0) : null;
    }
}
