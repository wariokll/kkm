using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Retail.BackOffice.Desktop;

// One isolated recovery slot per Linux OS profile. All file operations are relative to the
// verified directory descriptor and under its persistent interprocess lock.
internal sealed class LotWriteOffRecoveryStore : IDisposable
{
    internal const string Setting = "RETAIL_OFFICE_LOT_WRITE_OFF_RECOVERY_DIR";
    private const string LockName = "recovery.lock";
    internal const string PendingName = "pending.v1";
    internal const string StageName = "pending.v1.stage";
    internal const string ReconciledName = "pending.v1.reconciled";
    private const int NoFollow = 0x20000, CloseOnExec = 0x80000, DirectoryFlag = 0x10000, NonBlock = 0x800;
    private const int ReadWrite = 2, WriteOnly = 1, Create = 0x40, Exclusive = 0x80;
    private const int NotFound = 2;
    private const uint Mode600 = 0x180, Mode700 = 0x1c0;
    private const int MaxFile = 4096;
    private readonly SafeFileHandle directory;
    private readonly SafeFileHandle gate;

    private LotWriteOffRecoveryStore(SafeFileHandle directory, SafeFileHandle gate)
        => (this.directory,this.gate) = (directory,gate);

    internal static LotWriteOffRecoveryStore Open(string? path)
    {
        if (!OperatingSystem.IsLinux() || path is null || !Path.IsPathFullyQualified(path)
            || path.TrimEnd('/') != Path.GetFullPath(path).TrimEnd('/') || path == "/")
            throw new IOException("An explicitly configured private Linux recovery directory is required.");

        var root = NoSymlinks(path);
        try
        {
            Verify(root,0x4000 | Mode700);
            var held = Handle(Native.OpenAt(root,LockName,ReadWrite | Create | NonBlock | NoFollow | CloseOnExec,Mode600));
            try
            {
                Verify(held,0x8000 | Mode600);
                if (Native.Flock(held,2 | 4) != 0) throw new IOException("The station recovery slot is busy.");
                return new(root,held);
            }
            catch { held.Dispose(); throw; }
        }
        catch { root.Dispose(); throw; }
    }

    private static SafeFileHandle NoSymlinks(string path)
    {
        var current = Handle(Native.Open("/",DirectoryFlag | NoFollow | CloseOnExec));
        try
        {
            var segments = path.Split('/',StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < segments.Length; index++)
            {
                VerifyAncestor(current);
                var next = Handle(Native.OpenAt(current,segments[index],DirectoryFlag | NoFollow | CloseOnExec,0));
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    internal LotWriteOffRecoveryItem? Read()
    {
        // A stage file means the prior process did not complete publication; never ignore it.
        using (var staged = Existing(StageName))
            if (staged is not null) throw new InvalidDataException("Interrupted recovery publication.");
        using (var removed = Existing(ReconciledName))
            if (removed is not null) throw new InvalidDataException("Interrupted recovery retirement.");
        using var present = Existing(PendingName);
        if (present is null) return null;
        using var stream = new FileStream(present,FileAccess.Read);
        if (stream.Length is < 33 or > MaxFile) throw new InvalidDataException("Invalid recovery file length.");
        var file = new byte[stream.Length];
        stream.ReadExactly(file);
        if (stream.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(file.AsSpan(0,32),SHA256.HashData(file.AsSpan(32))))
            throw new InvalidDataException("Damaged recovery file.");
        try
        {
            var item = JsonSerializer.Deserialize<LotWriteOffRecoveryItem>(file.AsSpan(32))
                ?? throw new InvalidDataException("Invalid recovery record.");
            item.Decode();
            return item;
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid recovery file.",error); }
    }

    internal void Save(LotWriteOffRecoveryItem item)
    {
        item.Decode();
        if (Read() is not null) throw new InvalidDataException("Another write-off is still quarantined.");
        var body = JsonSerializer.SerializeToUtf8Bytes(item);
        if (body.Length + 32 > MaxFile) throw new InvalidDataException("Recovery record is too large.");
        using (var handle = Handle(Native.OpenAt(directory,StageName,
            WriteOnly | Create | Exclusive | NoFollow | CloseOnExec,Mode600)))
        {
            Verify(handle,0x8000 | Mode600);
            using var stream = new FileStream(handle,FileAccess.Write);
            stream.Write(SHA256.HashData(body));
            stream.Write(body);
            stream.Flush(flushToDisk:true);
        }
        if (Native.RenameAt2(directory,StageName,directory,PendingName,1) != 0 || Native.Fsync(directory) != 0)
            throw new IOException("Could not durably publish the recovery file.");
    }

    internal void Clear(LotWriteOffRecoveryItem expected)
    {
        var current = Read();
        if (current is null || !current.Same(expected)) throw new InvalidDataException("The recovery file changed.");
        // Preserve a quarantine marker if retirement itself tears before the verified unlink.
        if (Native.RenameAt2(directory,PendingName,directory,ReconciledName,1) != 0 || Native.Fsync(directory) != 0
            || Native.UnlinkAt(directory,ReconciledName,0) != 0)
            throw new IOException("Could not complete local reconciliation.");
        // The known terminal outcome was already confirmed and the tombstone rename synced.
        // If this final directory sync fails, a crash can only resurrect a blocking tombstone.
        _ = Native.Fsync(directory);
    }

    private SafeFileHandle? Existing(string name)
    {
        var fd = Native.OpenAt(directory,name,NoFollow | CloseOnExec | NonBlock,0);
        if (fd < 0 && Marshal.GetLastPInvokeError() == NotFound) return null;
        var handle = Handle(fd);
        try { Verify(handle,0x8000 | Mode600); return handle; }
        catch { handle.Dispose(); throw; }
    }

    private static SafeFileHandle Handle(int fd) => fd < 0
        ? throw new IOException("The private recovery directory or file could not be opened.")
        : new SafeFileHandle((IntPtr)fd,ownsHandle:true);

    private static void VerifyAncestor(SafeFileHandle handle)
    {
        const uint identityFields = 0x0F;
        if (Native.Statx(handle,"",0x1000,identityFields,out var info) != 0 || (info.Mask & identityFields) != identityFields
            || (info.Owner != 0 && info.Owner != Native.GetEuid()) || ((info.Mode & 0x12) != 0 && (info.Mode & 0x200) == 0))
            throw new IOException("An untrusted account could replace the path to the recovery directory.");
    }

    private static void Verify(SafeFileHandle handle,uint expected)
    {
        const uint identityFields = 0x0F; // TYPE | MODE | NLINK | UID
        if (Native.Statx(handle,"",0x1000,identityFields,out var info) != 0 || (info.Mask & identityFields) != identityFields
            || info.Owner != Native.GetEuid() || info.Mode != expected || (expected == (0x8000 | Mode600) && info.Links != 1))
            throw new IOException("Expected an owner-only recovery directory and regular owner-only files.");
    }

    public void Dispose()
    {
        gate.Dispose();
        directory.Dispose();
    }

    // statx has the same stable layout on Linux x64 and Linux Arm64. Other operating systems
    // are rejected before invoking libc. No ACL or permission weakening is performed.
    [StructLayout(LayoutKind.Explicit,Size=256)]
    private struct StatxInfo
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(28)] public ushort Mode;
    }

    private static class Native
    {
        [DllImport("libc",EntryPoint="open",SetLastError=true)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string name,int flags);
        [DllImport("libc",EntryPoint="openat",SetLastError=true)]
        internal static extern int OpenAt(SafeFileHandle directory,[MarshalAs(UnmanagedType.LPUTF8Str)] string name,int flags,uint mode);
        [DllImport("libc",EntryPoint="statx",SetLastError=true)]
        internal static extern int Statx(SafeFileHandle handle,[MarshalAs(UnmanagedType.LPUTF8Str)] string name,int flags,uint mask,out StatxInfo info);
        [DllImport("libc",EntryPoint="geteuid")]
        internal static extern uint GetEuid();
        [DllImport("libc",EntryPoint="flock",SetLastError=true)]
        internal static extern int Flock(SafeFileHandle handle,int flags);
        [DllImport("libc",EntryPoint="fsync",SetLastError=true)]
        internal static extern int Fsync(SafeFileHandle handle);
        [DllImport("libc",EntryPoint="renameat2",SetLastError=true)]
        internal static extern int RenameAt2(SafeFileHandle oldDirectory,[MarshalAs(UnmanagedType.LPUTF8Str)] string oldName,
            SafeFileHandle newDirectory,[MarshalAs(UnmanagedType.LPUTF8Str)] string newName,uint flags);
        [DllImport("libc",EntryPoint="unlinkat",SetLastError=true)]
        internal static extern int UnlinkAt(SafeFileHandle directory,[MarshalAs(UnmanagedType.LPUTF8Str)] string name,int flags);
    }
}
