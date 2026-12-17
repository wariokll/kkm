#if EXACT_LOT_FIXTURE
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Retail.ExactLot.Fixture.V1;

namespace Retail.Register.Desktop;

internal sealed record ExactLotFixtureOptions(Uri Endpoint, string Warehouse, string Register, string Cashier,
    string PriceType, string Token, string StatePath)
{
    internal string Scope => string.Join('|', Endpoint.AbsoluteUri, Warehouse, Register, Cashier, PriceType,
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Token))));

    internal static ExactLotFixtureOptions Read()
    {
        static string ReadEnv(string key) => Environment.GetEnvironmentVariable("RETAIL_EXACT_LOT_" + key) ?? "";
        static string Id(string key) => Guid.TryParseExact(ReadEnv(key), "D", out var id) && id != Guid.Empty
            ? id.ToString() : throw new InvalidDataException("Нет явной привязки учебного склада, кассы, кассира или типа цены.");
        var statePath = ReadEnv("STATE");
        var options = new ExactLotFixtureOptions(new Uri(ReadEnv("ENDPOINT"), UriKind.Absolute), Id("WAREHOUSE"),
            Id("REGISTER"), Id("CASHIER"), Id("PRICE_TYPE"), ReadEnv("TOKEN"), statePath);
        options.Validate();
        return options;
    }

    internal void Validate()
    {
        if (Endpoint.Scheme != "http" || Endpoint.Host != "127.0.0.1" || Endpoint.Port < 1024 || Endpoint.AbsolutePath != "/"
            || Endpoint.UserInfo.Length != 0 || Endpoint.Query.Length != 0 || Endpoint.Fragment.Length != 0
            || Token.Length != 64 || !Token.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            || !new[] { Warehouse, Register, Cashier, PriceType }.All(id => Guid.TryParseExact(id, "D", out var parsed)
                && parsed != Guid.Empty && parsed.ToString() == id)
            || !Path.IsPathFullyQualified(StatePath) || Path.GetFileName(StatePath) != "exact-lot-fixture.sqlite"
            || !Directory.Exists(Path.GetDirectoryName(StatePath)))
            throw new InvalidDataException("Укажите отдельный учебный адрес 127.0.0.1, тестовый ключ и отдельный файл exact-lot-fixture.sqlite.");
    }

    internal void RequireBound(CapabilityReply cap)
    {
        if (!cap.SyntheticOnly || cap.Version != "exact-lot-fixture-v1" || cap.WarehouseId != Warehouse
            || cap.RegisterId != Register || cap.CashierId != Cashier || cap.PriceTypeId != PriceType)
            throw new InvalidDataException("Учебный хост не подтвердил привязку склада, терминала, кассира и типа цены.");
    }
}

internal sealed class ExactLotFixtureChannel : IDisposable
{
    private readonly GrpcChannel channel;
    private readonly Metadata headers;
    internal Retail.ExactLot.Fixture.V1.ExactLot.ExactLotClient Api { get; }
    internal ExactLotFixtureChannel(ExactLotFixtureOptions options, HttpMessageHandler? transport = null)
    {
        options.Validate();
        channel = GrpcChannel.ForAddress(options.Endpoint, new GrpcChannelOptions
        {
            HttpHandler = transport ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }, DisposeHttpClient = true
        });
        Api = new(channel);
        headers = new() { { "authorization", "Bearer " + options.Token } };
    }
    internal CallOptions Call(CancellationToken token) => new(headers, DateTime.UtcNow.AddSeconds(12), token);
    public void Dispose() => channel.Dispose();
}

internal enum ExactLotPhase { Draft = 1, Prepared, BeginPending, Begun, CommitPending, Done, CancelPending, Cancelled }
internal sealed record ExactLotFixtureIntent(ExactLotPhase Phase, PrepareRequest Request, SaleQuote? Quote);

internal sealed class ExactLotFixtureJournal
{
    private const int ApplicationId = 0x45584c54; // EXLT; never open a cash-register DB as a journal.
    private readonly string path;
    private readonly string scope;
    internal ExactLotFixtureJournal(ExactLotFixtureOptions options)
    {
        options.Validate();
        path = options.StatePath;
        scope = options.Scope;
        var created = false;
        // CreateNew avoids truncating or claiming any existing DB, including an empty one.
        try
        {
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var empty = new FileStream(path, create);
            created = true;
        }
        catch (IOException) when (File.Exists(path)) { }
        using var db = Open(validate: !created);
        if (!created) return;
        using var initialize = db.CreateCommand();
        initialize.CommandText = $"""
            BEGIN IMMEDIATE;
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version=1;
            CREATE TABLE fixture_intent (
              singleton INTEGER PRIMARY KEY CHECK(singleton=1), scope TEXT NOT NULL, phase INTEGER NOT NULL,
              request BLOB NOT NULL, quote BLOB
            );
            COMMIT;
            """;
        initialize.ExecuteNonQuery();
    }

    internal ExactLotFixtureIntent? Read()
    {
        using var db = Open();
        using var get = db.CreateCommand();
        get.CommandText = "SELECT scope, phase, request, quote FROM fixture_intent WHERE singleton=1;";
        using var row = get.ExecuteReader();
        if (!row.Read()) return null;
        var phase = (ExactLotPhase)row.GetInt32(1);
        if (row.GetString(0) != scope || !Enum.IsDefined(phase) || row.IsDBNull(3) != (phase == ExactLotPhase.Draft))
            throw new InvalidDataException("Журнал принадлежит другому учебному контексту или повреждён. Запрос не отправлен.");
        return new(phase, PrepareRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(2)),
            row.IsDBNull(3) ? null : SaleQuote.Parser.ParseFrom(row.GetFieldValue<byte[]>(3)));
    }

    internal ExactLotFixtureIntent Create(PrepareRequest request)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO fixture_intent (singleton, scope, phase, request) VALUES(1,$scope,1,$request);";
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$request", request.ToByteArray());
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Учебный журнал не сохранил UUID.");
        return new(ExactLotPhase.Draft, request, null);
    }

    internal ExactLotFixtureIntent Advance(ExactLotFixtureIntent before, ExactLotPhase next, SaleQuote? quote = null)
    {
        // Single full-sync SQLite transaction bound to the exact previous bytes; concurrent UI jobs cannot overwrite another intent.
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE fixture_intent SET phase=$next, quote=$newQuote
            WHERE singleton=1 AND scope=$scope AND phase=$prior AND request=$request AND quote IS $oldQuote;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$next", (int)next);
        command.Parameters.AddWithValue("$prior", (int)before.Phase);
        command.Parameters.AddWithValue("$request", before.Request.ToByteArray());
        command.Parameters.AddWithValue("$oldQuote", (object?)before.Quote?.ToByteArray() ?? DBNull.Value);
        var saved = quote ?? before.Quote;
        command.Parameters.AddWithValue("$newQuote", (object?)saved?.ToByteArray() ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Учебный журнал уже изменён. Откройте его заново.");
        return new(next, before.Request, saved);
    }

    internal void ClearCompleted(ExactLotFixtureIntent completed)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM fixture_intent WHERE singleton=1 AND scope=$scope AND phase=$phase AND request=$request;";
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$phase", (int)completed.Phase);
        command.Parameters.AddWithValue("$request", completed.Request.ToByteArray());
        if (completed.Phase is not (ExactLotPhase.Done or ExactLotPhase.Cancelled) || command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("Нельзя удалить незавершённое учебное намерение.");
    }

    private SqliteConnection Open(bool validate = true)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Учебный журнал не может быть ссылкой на другой файл.");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false,
            Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 2 }.ToString());
        try
        {
            db.Open();
            using var check = db.CreateCommand();
            if (validate)
            {
                check.CommandText = "PRAGMA application_id;";
                var format = (long)check.ExecuteScalar()!;
                check.CommandText = "PRAGMA user_version;";
                if (format != ApplicationId || (long)check.ExecuteScalar()! != 1)
                    throw new InvalidDataException("Этот файл не является журналом учебной точной партии.");
            }
            check.CommandText = "PRAGMA synchronous=FULL;";
            check.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
}
#endif
