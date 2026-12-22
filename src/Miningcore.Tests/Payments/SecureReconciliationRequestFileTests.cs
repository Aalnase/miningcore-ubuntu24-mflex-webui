using Miningcore.Payments;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Miningcore.Tests.Payments;

public class SecureReconciliationRequestFileTests
{
    [Fact]
    public async Task ReadAsync_ReadsOwnedRegularFileWithSafeMode()
    {
        using var temp = new TempRequestFile("{\"action\":\"test\"}");

        var result = await SecureReconciliationRequestFile.ReadAsync(temp.Path, CancellationToken.None);

        Assert.Equal("{\"action\":\"test\"}", result);
    }

    [Fact]
    public async Task ReadAsync_RejectsSymbolicLink()
    {
        using var temp = new TempRequestFile("{}");
        var link = temp.Path + ".link";
        File.CreateSymbolicLink(link, temp.Path);
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                SecureReconciliationRequestFile.ReadAsync(link, CancellationToken.None));
        }
        finally
        {
            File.Delete(link);
        }
    }

    [Fact]
    public async Task ReadAsync_RejectsGroupWritableFile()
    {
        using var temp = new TempRequestFile("{}", UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupWrite);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureReconciliationRequestFile.ReadAsync(temp.Path, CancellationToken.None));

        Assert.Contains("mode 0600", ex.Message);
    }

    [Theory]
    [InlineData(416)] // 0640
    [InlineData(448)] // 0700
    [InlineData(256)] // 0400
    public async Task ReadAsync_RejectsEveryModeOtherThan0600(int mode)
    {
        using var temp = new TempRequestFile("{}", (UnixFileMode) mode);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureReconciliationRequestFile.ReadAsync(temp.Path, CancellationToken.None));

        Assert.Contains("mode 0600", ex.Message);
    }

    [Fact]
    public async Task ReadAsync_RejectsHardLinkedFile()
    {
        using var temp = new TempRequestFile("{}");
        var link = temp.Path + ".hardlink";
        Assert.Equal(0, Link(temp.Path, link));
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SecureReconciliationRequestFile.ReadAsync(temp.Path, CancellationToken.None));

            Assert.Contains("exactly one hard link", ex.Message);
        }
        finally
        {
            File.Delete(link);
        }
    }

    [Fact]
    public async Task ReadAsync_RejectsFileNotOwnedByRoot()
    {
        using var temp = new TempRequestFile("{}");
        Assert.Equal(0, Chown(temp.Path, 65534, 65534));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureReconciliationRequestFile.ReadAsync(temp.Path, CancellationToken.None));

        Assert.Contains("owned by root", ex.Message);
    }

    [Fact]
    public async Task ReadAsync_RejectsOversizedFile()
    {
        using var temp = new TempRequestFile(new string('x', 65537));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureReconciliationRequestFile.ReadAsync(temp.Path, CancellationToken.None));

        Assert.Contains("exceeds 65536 bytes", ex.Message);
    }

    private sealed class TempRequestFile : IDisposable
    {
        public TempRequestFile(string content,
            UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"miningcore-reconcile-{Guid.NewGuid():N}");
            File.WriteAllText(Path, content);
            File.SetUnixFileMode(Path, mode);
        }

        public string Path { get; }

        public void Dispose() => File.Delete(Path);
    }

    [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    private static extern int Chown(string path, uint owner, uint group);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existingPath, string newPath);
}
