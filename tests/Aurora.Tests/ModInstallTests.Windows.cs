using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>正常安装 / 覆盖更新 / 失败回滚（F1 的新流程）。</summary>
public sealed partial class ModInstallTests
{
    [Fact]
    public void Update_OldFileLocked_RefusedAndOldVersionIntact()
    {
        using var game = new TestGame();
        var foo = game.AddMod("Foo", "Foo", "1.0", ("Foo.dll", "old"));
        var zip = game.MakeZip("Foo", "2.0", ("Foo.dll", "new"));

        bool success;
        using (new FileStream(Path.Combine(foo, "Foo.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            success = game.Mods().InstallFromZip(zip).Success;
        }

        Assert.False(success);
        Assert.Equal("old", game.Read("Foo", "Foo.dll"));
        Assert.Contains("1.0", game.Read("Foo", "Info.json"));
        Assert.Empty(game.TempFolders());
    }

    /// <summary>
    /// 旧目录里可能有几十 GB 的 Workspace / 渲染缓存。更新时必须保留它，
    /// 但不应该把整份文件复制到暂存目录——用文件 ID 验证它确实是硬链接。
    /// </summary>
    [Fact]
    public void Update_LargeOldFile_PreservedWithoutCopying()
    {
        using var game = new TestGame();
        var oldFolder = game.AddMod("Foo", "Foo", "1.0", ("Foo.dll", "old"));
        var bigFile = Path.Combine(oldFolder, "Workspace", "render.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(bigFile)!);
        using (var stream = new FileStream(bigFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(8L * 1024 * 1024);
        }

        var before = FileIdentity(bigFile);

        var result = game.Mods().InstallFromZip(game.MakeZip("Foo", "2.0", ("Foo.dll", "new")));

        Assert.True(result.Success, result.Message);
        var afterFile = Path.Combine(game.ModsPath, "Foo", "Workspace", "render.bin");
        Assert.True(File.Exists(afterFile));
        Assert.Equal(before, FileIdentity(afterFile));
        Assert.Equal("new", game.Read("Foo", "Foo.dll"));
    }

    private static string FileIdentity(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw new IOException($"GetFileInformationByHandle failed: {Marshal.GetLastWin32Error()}");
        }

        return $"{info.VolumeSerialNumber}:{info.FileIndexHigh}:{info.FileIndexLow}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
}
