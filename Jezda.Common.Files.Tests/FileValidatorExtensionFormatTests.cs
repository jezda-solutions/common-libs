using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Jezda.Common.Files.Detection;
using Jezda.Common.Files.Security;
using Jezda.Common.Files.Validation;
using Microsoft.Extensions.Options;
using Xunit;

namespace Jezda.Common.Files.Tests;

public class FileValidatorExtensionFormatTests
{
    [Theory]
    [InlineData("php")]
    [InlineData(".php")]
    [InlineData(".PHP")]
    public async Task ValidateAsync_BlockedExtension_IsRejectedWithOrWithoutLeadingDot(string configured)
    {
        var options = new FileValidationOptions { BlockedExtensions = [configured] };

        var result = await ValidateAsync(options, "page.php");

        Assert.Equal([FileValidationErrorCode.InvalidExtension], result.Errors.Select(e => e.Code));
    }

    [Theory]
    [InlineData("txt")]
    [InlineData(".txt")]
    [InlineData(".TXT")]
    public async Task ValidateAsync_AllowedExtension_IsAcceptedWithOrWithoutLeadingDot(string configured)
    {
        var options = new FileValidationOptions { AllowedExtensions = [configured] };

        var result = await ValidateAsync(options, "notes.txt");

        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task ValidateAsync_AllowedExtensionWithLeadingDot_StillRejectsOtherFiles()
    {
        var options = new FileValidationOptions { AllowedExtensions = [".pdf"] };

        var other = await ValidateAsync(options, "notes.txt");
        var withoutExtension = await ValidateAsync(options, "notes");

        Assert.Equal([FileValidationErrorCode.InvalidExtension], other.Errors.Select(e => e.Code));
        Assert.Equal([FileValidationErrorCode.InvalidExtension], withoutExtension.Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task ValidateAsync_OverridesWithLeadingDot_AreApplied()
    {
        var options = new FileValidationOptions();

        var blocked = await ValidateAsync(options, "page.php", new FileValidationOverrides { BlockedExtensions = [".php"] });
        var allowed = await ValidateAsync(options, "notes.txt", new FileValidationOverrides { AllowedExtensions = [".txt"] });

        Assert.Equal([FileValidationErrorCode.InvalidExtension], blocked.Errors.Select(e => e.Code));
        Assert.True(allowed.IsValid);
    }

    private static async Task<FileValidationResult> ValidateAsync(
        FileValidationOptions options, string fileName, FileValidationOverrides? overrides = null)
    {
        var validator = new FileValidator(new MagicNumberMimeTypeDetector(), new NoopFileScanner(), Options.Create(options));
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("plain text"));
        return await validator.ValidateAsync(content, fileName, overrides);
    }
}
