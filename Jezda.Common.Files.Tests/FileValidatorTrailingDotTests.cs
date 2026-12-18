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

public class FileValidatorTrailingDotTests
{
    [Theory]
    [InlineData("run.bat.", FileValidationErrorCode.ExecutableBlocked)]
    [InlineData("run.bat. .", FileValidationErrorCode.ExecutableBlocked)]
    [InlineData("page.php.", FileValidationErrorCode.InvalidExtension)]
    public async Task ValidateAsync_BlockedExtensionBeforeTrailingDots_IsRejected(string fileName, FileValidationErrorCode expected)
    {
        var validator = new FileValidator(
            new MagicNumberMimeTypeDetector(),
            new NoopFileScanner(),
            Options.Create(new FileValidationOptions { BlockedExtensions = ["php"] }));
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("plain text"));

        var result = await validator.ValidateAsync(content, fileName);

        Assert.False(result.IsValid);
        Assert.Contains(expected, result.Errors.Select(e => e.Code));
    }
}
