using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Jezda.Common.Files.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace Jezda.Common.Files.Tests;

public sealed class StoragePathContainmentTests : IDisposable
{
    private readonly string _parent;
    private readonly string _root;
    private readonly LocalFileStorage _storage;

    public StoragePathContainmentTests()
    {
        _parent = Path.Combine(Path.GetTempPath(), "Jezda.Common.Files.Tests", Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_parent, "root");
        _storage = new LocalFileStorage(Options.Create(new FileStorageOptions { RootPath = _root }));
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); } catch { /* ignore */ }
    }

    private static MemoryStream Content() => new(Encoding.UTF8.GetBytes("data"));

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    public async Task SaveAsync_SubPathEscapingRoot_Throws(string subPath)
    {
        await using var stream = Content();

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", subPath));

        Assert.False(Directory.Exists(Path.Combine(_parent, "outside")));
        Assert.Empty(Directory.GetFiles(_parent, "*", SearchOption.TopDirectoryOnly));
    }

    // A sub-path that names no folder would store the file in the shared root instead of the
    // caller's folder; on Linux "\" is not a separator, so it would create a folder named "\".
    [Theory]
    [InlineData(".")]
    [InlineData("./")]
    [InlineData("./.")]
    [InlineData(" . ")]
    [InlineData("\\")]
    [InlineData(".\\")]
    public async Task SaveAsync_SubPathNamingNoFolder_Throws(string subPath)
    {
        await using var stream = Content();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", subPath));

        Assert.Equal("subPath", ex.ParamName);
        Assert.DoesNotContain("dots and whitespace", ex.Message);
        Assert.False(Directory.Exists(_root) && Directory.EnumerateFileSystemEntries(_root).Any());
    }

    // Windows trims trailing dots, so "..." would resolve to the root itself. The dots-and-whitespace
    // segment rule now rejects it first on every OS; this keeps the Windows case covered end to end.
    [Fact]
    public async Task SaveAsync_SubPathResolvingToRootOnWindows_Throws()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var stream = Content();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", "..."));

        Assert.Equal("subPath", ex.ParamName);
    }

    [Theory]
    [InlineData("./tenant-a", "tenant-a")]
    [InlineData("tenant-a/./docs", "tenant-a/docs")]
    public async Task SaveAsync_SubPathWithDotSegments_StoresUnderNamedFolder(string subPath, string expected)
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, "doc.txt", subPath);

        var folder = Path.GetFullPath(Path.Combine(_root, expected));
        Assert.StartsWith(folder + Path.DirectorySeparatorChar, Path.GetFullPath(Path.Combine(_root, descriptor.RelativePath)));
    }

    // On Linux "\" is not a separator; it must still split folders, so the public URL (which
    // turns "\" into "/") points at the file that was actually written.
    [Fact]
    public async Task SaveAsync_BackslashSubPath_StoresInNestedFolders()
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, "doc.txt", "tenant-a\\docs");

        var folder = Path.GetFullPath(Path.Combine(_root, "tenant-a", "docs"));
        Assert.StartsWith(folder + Path.DirectorySeparatorChar, Path.GetFullPath(Path.Combine(_root, descriptor.RelativePath)));
        Assert.Single(Directory.EnumerateDirectories(_root));
    }

    [Theory]
    [InlineData("tenant-a/ /docs")]
    [InlineData("tenant-a/ . /docs")]
    [InlineData("tenant-a/ ")]
    [InlineData("tenant-a\\ \\docs")]
    [InlineData("tenant-b/.. /tenant-a")]
    [InlineData("tenant-b/... /tenant-a")]
    [InlineData("tenant-a/.../docs")]
    [InlineData("...")]
    public async Task SaveAsync_SubPathWithBlankSegment_Throws(string subPath)
    {
        await using var stream = Content();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", subPath));

        Assert.Equal("subPath", ex.ParamName);
        Assert.Contains("only of dots and whitespace", ex.Message);
        Assert.False(Directory.Exists(_root) && Directory.EnumerateFileSystemEntries(_root).Any());
    }

    [Fact]
    public async Task SaveAsync_RootedSubPath_Throws()
    {
        var rooted = Path.Combine(_parent, "elsewhere");
        await using var stream = Content();

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", rooted));

        Assert.False(Directory.Exists(rooted));
    }

    [Fact]
    public async Task SaveAsync_FileNameEscapingRoot_Throws()
    {
        // The storage prefixes "<guid>-", which turns the first ".." into a folder name; the next
        // four climb out of that folder and yyyy/MM/dd, and the sixth lands in the root's parent.
        await using var stream = Content();

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "../../../../../../escaped.txt"));

        Assert.Empty(Directory.GetFiles(_parent, "*escaped.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SaveAsync_NestedSubPath_StoresUnderRoot()
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, "doc.txt", "work-items/42");

        var fullPath = Path.GetFullPath(Path.Combine(_root, descriptor.RelativePath));
        Assert.StartsWith(Path.Combine(Path.GetFullPath(_root), "work-items", "42"), fullPath);
        Assert.True(File.Exists(fullPath));
    }

    [Fact]
    public async Task SaveAsync_SubPathReachingSiblingFolder_Throws()
    {
        // Stays inside the root but leaves tenant-a's folder for tenant-b's
        await using var stream = Content();

        var tenantB = Directory.CreateDirectory(Path.Combine(_root, "tenant-b")).FullName;

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", "tenant-a/../tenant-b"));

        Assert.Empty(Directory.EnumerateFileSystemEntries(tenantB));
    }

    [Fact]
    public async Task SaveAsync_RootedSubPathInsideRoot_Throws()
    {
        // Path.Combine drops RootPath for a rooted second argument, so this one contains no ".."
        // and still points at tenant-b's folder inside the root
        await using var stream = Content();
        var tenantB = Directory.CreateDirectory(Path.Combine(_root, "tenant-b")).FullName;

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, "doc.txt", tenantB));

        Assert.Empty(Directory.EnumerateFileSystemEntries(tenantB));
    }

    [Fact]
    public async Task SaveAsync_FileNameReachingSiblingFolder_Throws()
    {
        // The "<guid>-" prefix turns the first ".." into a folder name; the next four climb out of
        // it and yyyy/MM/dd, the fifth out of tenant-a, so the file would land in tenant-b
        await using var stream = Content();

        var tenantB = Directory.CreateDirectory(Path.Combine(_root, "tenant-b")).FullName;

        await Assert.ThrowsAsync<ArgumentException>(
            () => _storage.SaveAsync(stream, "../../../../../../tenant-b/evil.txt", "tenant-a"));

        Assert.Empty(Directory.EnumerateFileSystemEntries(tenantB));
    }

    [Fact]
    public async Task DeleteAsync_WithFilesystemRootAsRootPath_DoesNotThrow()
    {
        var fsRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var storage = new LocalFileStorage(Options.Create(new FileStorageOptions { RootPath = fsRoot }));

        var deleted = await storage.DeleteAsync($"missing-{Guid.NewGuid():N}.txt");

        Assert.False(deleted);
    }

    [Fact]
    public async Task DeleteAsync_SiblingWithRootAsPrefix_ThrowsAndKeepsFile()
    {
        // "<parent>/root-other" starts with "<parent>/root" as a string but is outside the root
        var sibling = Path.Combine(_parent, "root-other");
        Directory.CreateDirectory(sibling);
        var victim = Path.Combine(sibling, "victim.txt");
        await File.WriteAllTextAsync(victim, "keep");

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.DeleteAsync("../root-other/victim.txt"));

        Assert.True(File.Exists(victim));
    }

    [Fact]
    public async Task OpenReadAsync_RelativePathEscapingRoot_Throws()
    {
        Directory.CreateDirectory(_parent);
        await File.WriteAllTextAsync(Path.Combine(_parent, "secret.txt"), "secret");

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.OpenReadAsync("../secret.txt"));
    }

    [Fact]
    public async Task DeleteAsync_RelativePathEscapingRoot_ThrowsAndKeepsFile()
    {
        Directory.CreateDirectory(_parent);
        var victim = Path.Combine(_parent, "victim.txt");
        await File.WriteAllTextAsync(victim, "keep");

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.DeleteAsync("../victim.txt"));

        Assert.True(File.Exists(victim));
    }

    [Fact]
    public async Task DeleteAsync_RootedRelativePath_Throws()
    {
        Directory.CreateDirectory(_parent);
        var victim = Path.Combine(_parent, "victim.txt");
        await File.WriteAllTextAsync(victim, "keep");

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.DeleteAsync(victim));

        Assert.True(File.Exists(victim));
    }

    [Theory]
    [InlineData("a\\b.txt")]
    [InlineData("a/b.txt")]
    [InlineData("\\evil.txt")]
    [InlineData("report.pdf\\")]
    public async Task SaveAsync_FileNameWithSeparator_ThrowsOnEveryOs(string fileName)
    {
        // On Linux "\" is no separator, so Path.GetFileName keeps it; the stored file would then
        // have a "\" in its name, and GetPublicUrl would turn it into "/" and point at a 404.
        await using var stream = Content();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveAsync(stream, fileName));

        Assert.Equal("fileName", ex.ParamName);
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }
}
