using Npgsql;

namespace Retail.Server.Access;

internal sealed partial class AccountStore
{
    private static async Task InitializeRegisterSessionCertificateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var check = Command(connection, transaction, "SELECT 1 FROM access_schema WHERE version = 6;");
        if (await check.ExecuteScalarAsync() is not null) return;
        await using var schema = Command(connection, transaction, """
            ALTER TABLE access_session ADD COLUMN client_certificate_sha256 text
                CHECK (client_certificate_sha256 IS NULL OR (register_id IS NOT NULL AND
                       length(client_certificate_sha256) = 64 AND client_certificate_sha256 ~ '^[0-9a-f]{64}$'));
            ALTER TABLE access_register_ticket ADD COLUMN client_certificate_sha256 text
                CHECK (client_certificate_sha256 IS NULL OR (length(client_certificate_sha256) = 64 AND
                       client_certificate_sha256 ~ '^[0-9a-f]{64}$'));
            INSERT INTO access_schema VALUES (6);
            """);
        await schema.ExecuteNonQueryAsync();
    }
}
