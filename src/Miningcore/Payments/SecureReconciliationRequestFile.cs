using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Miningcore.Payments;

internal static class SecureReconciliationRequestFile
{
    private const int MaxBytes = 64 * 1024;
    private const int O_CloExec = 0x80000;
    private const int O_NoFollow = 0x20000;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxBasicStats = 0x07ff;
    private const ushort SIfmt = 0xf000;
    private const ushort SIfreg = 0x8000;
    private const ushort PermissionMask = 0x0fff;
    private const ushort RequiredPermissions = 0x0180; // 0600

    public static async Task<string> ReadAsync(string path, CancellationToken ct)
    {
        if(!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Secure reconciliation request files require Linux");

        var fd = Open(path, O_CloExec | O_NoFollow);
        if(fd < 0)
            throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);

        using var handle = new SafeFileHandle(fd, true);
        var before = GetStat(fd);
        Validate(before);

        var bytes = new byte[checked((int) before.Size) + 1];
        var read = 0;
        Statx after;
        using(var stream = new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false))
        {
            while(read < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(read), ct);
                if(count == 0)
                    break;
                read += count;
            }

            after = GetStat(fd);
        }

        Validate(after);

        if(read > MaxBytes)
            throw new InvalidOperationException($"Reconciliation request file exceeds {MaxBytes} bytes");

        if(before.Ino != after.Ino || before.Size != after.Size ||
            before.MTimeSec != after.MTimeSec || before.MTimeNsec != after.MTimeNsec ||
            before.CTimeSec != after.CTimeSec || before.CTimeNsec != after.CTimeNsec ||
            (ulong) read != before.Size)
            throw new InvalidOperationException("Reconciliation request file changed while being read");

        return new UTF8Encoding(false, true).GetString(bytes, 0, read);
    }

    private static Statx GetStat(int fd)
    {
        if(StatxCall(fd, string.Empty, AtEmptyPath, StatxBasicStats, out var stat) != 0)
            throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        return stat;
    }

    private static void Validate(Statx stat)
    {
        if((stat.Mode & SIfmt) != SIfreg)
            throw new InvalidOperationException("Reconciliation request must be a regular file");
        if(stat.Uid != 0)
            throw new InvalidOperationException("Reconciliation request must be owned by root");
        if(stat.Nlink != 1)
            throw new InvalidOperationException("Reconciliation request must have exactly one hard link");
        if((stat.Mode & PermissionMask) != RequiredPermissions)
            throw new InvalidOperationException("Reconciliation request must have mode 0600");
        if(stat.Size > MaxBytes)
            throw new InvalidOperationException($"Reconciliation request file exceeds {MaxBytes} bytes");
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatxCall(int dirfd, string pathname, int flags, uint mask, out Statx stat);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(16)] public uint Nlink;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Ino;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long CTimeSec;
        [FieldOffset(104)] public uint CTimeNsec;
        [FieldOffset(112)] public long MTimeSec;
        [FieldOffset(120)] public uint MTimeNsec;
    }
}
