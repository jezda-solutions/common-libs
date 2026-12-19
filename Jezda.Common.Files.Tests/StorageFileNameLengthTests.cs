using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Jezda.Common.Files.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace Jezda.Common.Files.Tests;

public sealed class StorageFileNameLengthTests : IDisposable
{
    // NAME_MAX on Linux is 255 bytes; LocalFileStorage prefixes "<guid:N>-" (33 bytes).
    private const int MaxNameBytes = 255;

    private readonly string _root;
    private readonly LocalFileStorage _storage;

    public StorageFileNameLengthTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "Jezda.Common.Files.Tests", Guid.NewGuid().ToString("N"));
        _storage = new LocalFileStorage(Options.Create(new FileStorageOptions { RootPath = _root }));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private static MemoryStream Content() => new(Encoding.UTF8.GetBytes("data"));

    private string StoredName(FileDescriptor descriptor)
    {
        var fullPath = Path.Combine(_root, descriptor.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath));
        return Path.GetFileName(fullPath);
    }

    [Fact]
    public async Task SaveAsync_NameThatFitsAfterPrefix_IsStoredUnchanged()
    {
        var fileName = new string('a', MaxNameBytes - 33 - 4) + ".pdf";
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.Equal(MaxNameBytes, Encoding.UTF8.GetByteCount(stored));
        Assert.EndsWith("-" + fileName, stored);
    }

    [Fact]
    public async Task SaveAsync_AsciiNameTooLongForPrefix_TruncatesBaseAndKeepsExtension()
    {
        var fileName = new string('a', 236) + ".pdf";
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.Equal(MaxNameBytes, Encoding.UTF8.GetByteCount(stored));
        Assert.EndsWith(".pdf", stored);
        Assert.Equal(fileName, descriptor.Name);
        Assert.Equal("application/pdf", descriptor.MimeType);
    }

    [Fact]
    public async Task SaveAsync_MultiByteNameUnderCharLimit_FitsInBytes()
    {
        // 200 chars pass a 255-char policy, but Cyrillic takes 2 bytes per char in UTF-8
        var fileName = new string('ш', 200) + ".txt";
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.True(Encoding.UTF8.GetByteCount(stored) <= MaxNameBytes);
        Assert.EndsWith("ш.txt", stored);
    }

    [Fact]
    public async Task SaveAsync_SurrogatePairsAtCut_AreNotSplit()
    {
        var fileName = string.Concat(System.Linq.Enumerable.Repeat("😀", 100)) + ".png";
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.True(Encoding.UTF8.GetByteCount(stored) <= MaxNameBytes);
        Assert.EndsWith("😀.png", stored);
        Assert.DoesNotContain('�', stored);
        Assert.False(char.IsSurrogate(stored[^5]) && !char.IsSurrogatePair(stored[^6], stored[^5]));
    }

    [Fact]
    public async Task SaveAsync_ExtensionTooLongToKeep_TruncatesWholeName()
    {
        var fileName = "a." + new string('x', 300);
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.Equal(MaxNameBytes, Encoding.UTF8.GetByteCount(stored));
        Assert.StartsWith("a_xxx", stored[33..]);
    }

    [Theory]
    [InlineData(".bat", ".", 111)] // the last extension is too long to keep
    [InlineData(".php", ".", 111)]
    public async Task SaveAsync_CutAfterInnerExtension_DoesNotExposeIt(string inner, string separator, int tail)
    {
        // 109 two-byte chars + a 4-byte inner extension fill the 222 bytes left after the prefix
        var fileName = new string('ш', 109) + inner + separator + new string('ш', tail);
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.Equal(string.Empty, Path.GetExtension(stored));
        Assert.EndsWith("ш" + inner.Replace('.', '_'), stored);
        Assert.Equal(fileName, descriptor.Name);
    }

    [Theory]
    [InlineData(108, 141, ". ")] // the cut ends right after ".bat", the kept ". " disappears on Windows
    public async Task SaveAsync_LongNameWithTrailingSpace_DoesNotExposeInnerExtension(int head, int tail, string end)
    {
        var fileName = new string('ш', head) + ".bat" + new string('ш', tail) + end;
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        // Windows drops trailing dots and spaces; trim them here so the test proves it on every OS
        var stored = StoredName(descriptor).TrimEnd('.', ' ');
        Assert.Equal(string.Empty, Path.GetExtension(stored));
        Assert.True(Encoding.UTF8.GetByteCount(stored) <= MaxNameBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SaveAsync_BlankName_FallsBackToFile(string fileName)
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        Assert.Equal("file", descriptor.Name);
        Assert.EndsWith("-file", StoredName(descriptor));
    }

    [Theory]
    [InlineData("run.bat.", "run.bat")]
    [InlineData("run.bat ", "run.bat")]
    [InlineData("run.bat. . ", "run.bat")]
    [InlineData("report.pdf", "report.pdf")]
    public async Task SaveAsync_TrailingDotsOrSpaces_AreRemovedBeforeStoring(string fileName, string expected)
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        // Windows drops trailing dots and spaces on its own; the stored name must already lack them
        Assert.EndsWith("-" + expected, StoredName(descriptor));
        Assert.Equal(expected, descriptor.Name);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData(". . ")]
    public async Task SaveAsync_NameOfOnlyDotsAndSpaces_FallsBackToFile(string fileName)
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        Assert.Equal("file", descriptor.Name);
        Assert.EndsWith("-file", StoredName(descriptor));
    }

    [Fact]
    public async Task SaveAsync_LongNameWithTrailingSpaceAfterExtension_StaysWithinLimitAndKeepsTrimmedExtension()
    {
        var fileName = new string('ш', 250) + ".bat ";
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, fileName);

        var stored = StoredName(descriptor);
        Assert.EndsWith(".bat", stored);
        Assert.True(Encoding.UTF8.GetByteCount(stored) <= MaxNameBytes);
    }

    [Fact]
    public async Task SaveAsync_TrailingLineFeed_IsRemoved()
    {
        await using var stream = Content();

        var descriptor = await _storage.SaveAsync(stream, "run.bat\n");

        Assert.Equal("run.bat", descriptor.Name);
        Assert.EndsWith("-run.bat", StoredName(descriptor));
    }
}
