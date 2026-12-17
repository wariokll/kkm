using Google.Protobuf;
using Retail.Inventory.V1;
using Xunit;

#pragma warning disable CA1416 // These disposable fixtures are gated on Linux before creating files.

namespace Retail.BackOffice.Desktop.Tests;

public sealed class LotWriteOffRecoveryStoreTests
{
    [Fact]
    public void EmptyAndDurablePacketSurviveReopen_OnlyExactCanClear()
    {
        if (!OperatingSystem.IsLinux()) return;
        InDirectory(path =>
        {
            var original = Make();
            using (var store = LotWriteOffRecoveryStore.Open(path))
            {
                Assert.Null(store.Read());
                store.Save(original);
                Assert.Throws<IOException>(() => LotWriteOffRecoveryStore.Open(path));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(path,LotWriteOffRecoveryStore.PendingName)));
            }
            using var reopened = LotWriteOffRecoveryStore.Open(path);
            Assert.True(reopened.Read()!.Same(original));
            Assert.Throws<InvalidDataException>(() => reopened.Save(Make()));
            Assert.Throws<InvalidDataException>(() => reopened.Clear(Make()));
            Assert.True(reopened.Read()!.Same(original));
            reopened.Clear(original);
            Assert.Null(reopened.Read());
        });
    }

    [Theory]
    [InlineData(LotWriteOffRecoveryStore.StageName)]
    [InlineData(LotWriteOffRecoveryStore.PendingName)]
    [InlineData(LotWriteOffRecoveryStore.ReconciledName)]
    public void CorruptOrTornPublicationIsQuarantinedAndNeverOverwritten(string file)
    {
        if (!OperatingSystem.IsLinux()) return;
        InDirectory(path =>
        {
            var damaged = Path.Combine(path,file);
            File.WriteAllBytes(damaged,new byte[256]);
            File.SetUnixFileMode(damaged,UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var store = LotWriteOffRecoveryStore.Open(path);
            Assert.Throws<InvalidDataException>(() => store.Read());
            Assert.Throws<InvalidDataException>(() => store.Save(Make()));
            Assert.Throws<InvalidDataException>(() => store.Clear(Make()));
            Assert.Equal(new byte[256],File.ReadAllBytes(damaged));
        });
    }

    [Fact]
    public void DoesNotFollowIntermediateSymlinkOrReadPublicFiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        InDirectory(path =>
        {
            var privateRoot = Directory.CreateDirectory(Path.Combine(path,"private"),UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(Path.Combine(privateRoot.FullName,"child"),UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var alias = Path.Combine(path,"alias");
            Directory.CreateSymbolicLink(alias,privateRoot.FullName);
            Assert.Throws<IOException>(() => LotWriteOffRecoveryStore.Open(Path.Combine(alias,"child")));
            var pending = Path.Combine(path,LotWriteOffRecoveryStore.PendingName);
            File.WriteAllBytes(pending,new byte[256]);
            File.SetUnixFileMode(pending,UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            using var store = LotWriteOffRecoveryStore.Open(path);
            Assert.Throws<IOException>(() => store.Read());
        });
    }

    private static LotWriteOffRecoveryItem Make()
    {
        static string Id() => Guid.CreateVersion7().ToString();
        var body = new PostWriteOffRequest
        {
            DocumentId = Id(),WarehouseId = Id(),Reason = "Synthetic",
            Lines = { new StockMovementLine { ProductId = Id(),LotId = 19,QuantityMilli = 250 } }
        };
        var packet = new RecoverableLotWriteOffRequest
        {
            Format = LotWriteOffRecoveryItem.Format, InventoryEpoch = Id(), EmployeeId = Id(), UninterruptedInstance = new('a',64),
            LotCode = "LOT1:22222222333333334444444455555555:19", WriteOff = body.ToByteString()
        };
        return new("http://127.0.0.1:5080","stock_clerk",packet.ToByteArray());
    }

    private static void InDirectory(Action<string> work)
    {
        var path = Directory.CreateTempSubdirectory("retail-recovery-unit-").FullName;
        try { work(path); }
        finally { Directory.Delete(path,recursive:true); }
    }
}
