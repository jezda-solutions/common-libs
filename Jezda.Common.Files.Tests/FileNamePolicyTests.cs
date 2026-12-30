using Jezda.Common.Files.Naming;
using System;
using Xunit;

namespace Jezda.Common.Files.Tests;

public class FileNamePolicyTests
{
    [Fact]
    public void Normalizes_And_Replaces_Invalid_Chars()
    {
        var policy = new FileNamePolicy
        {
            MaxFileNameLength = 50,
            NormalizeUnicode = true,
            ReplaceInvalidChars = true,
            ReplacementChar = '_'
        };

        var (isValid, normalized) = policy.ValidateAndNormalize("  čudno*ime?.txt  ");
        Assert.True(isValid);
        // Unicode slova su dozvoljena; nedozvoljeni znakovi zamenjeni
        Assert.Equal("čudno_ime_.txt", normalized);
    }

    [Fact]
    public void Prefixes_Reserved_Names()
    {
        var policy = new FileNamePolicy();
        var (isValid, normalized) = policy.ValidateAndNormalize("CON.txt");
        Assert.True(isValid);
        Assert.Equal("_CON.txt", normalized);
    }

    [Fact]
    public void Honors_AllowedPattern_Changed_After_First_Use()
    {
        var policy = new FileNamePolicy { ReplaceInvalidChars = false };
        Assert.True(policy.ValidateAndNormalize("abc.txt").isValid);

        policy.AllowedPattern = "^[a-z]+$";

        Assert.False(policy.ValidateAndNormalize("abc.txt").isValid);
        Assert.True(policy.ValidateAndNormalize("abc").isValid);
    }

    [Theory]
    [InlineData("evil.bat.", "evil.bat")]
    [InlineData("evil.bat. .", "evil.bat")]
    [InlineData("report.pdf...", "report.pdf")]
    [InlineData("CON.", "_CON")]
    [InlineData("a.b.txt", "a.b.txt")]
    public void Removes_Trailing_Dots_And_Spaces(string fileName, string expected)
    {
        var (isValid, normalized) = new FileNamePolicy().ValidateAndNormalize(fileName);

        Assert.True(isValid);
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void Removes_Trailing_Space_Left_By_The_Length_Cut()
    {
        var policy = new FileNamePolicy { MaxFileNameLength = 9 };

        Assert.Equal("evil.bat", policy.ValidateAndNormalize("evil.bat x").normalized);
    }

    [Theory]
    [InlineData("evil.bat\nx")]
    [InlineData("evil.bat\n.")]
    public void Removes_Trailing_Newline_Left_By_The_Length_Cut(string fileName)
    {
        var policy = new FileNamePolicy { MaxFileNameLength = 9 };

        Assert.Equal((true, "evil.bat"), policy.ValidateAndNormalize(fileName));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(". . .")]
    public void Rejects_Name_Of_Only_Dots_And_Spaces(string fileName)
    {
        var (isValid, normalized) = new FileNamePolicy().ValidateAndNormalize(fileName);

        Assert.False(isValid);
        Assert.Equal(string.Empty, normalized);
    }

    [Fact]
    public void Replaces_Newline_When_Pattern_Uses_Star()
    {
        var policy = new FileNamePolicy { AllowedPattern = "^[\\p{L}\\p{N}._\\- ]*$" };

        Assert.Equal((true, "evil.bat_x"), policy.ValidateAndNormalize("evil.bat\nx"));
    }

    [Theory]
    [InlineData("evil.bat\tx")]
    [InlineData("evil.bat\rx")]
    [InlineData("evil.bat\u00A0x")]
    public void Removes_Trailing_Whitespace_When_Pattern_Allows_It(string fileName)
    {
        var policy = new FileNamePolicy
        {
            MaxFileNameLength = 9,
            AllowedPattern = "^[\\p{L}\\p{N}._\\-\\s]+$"
        };

        Assert.Equal((true, "evil.bat"), policy.ValidateAndNormalize(fileName));
    }

    [Fact]
    public void Removes_Trailing_Newline_Without_Replacement()
    {
        var policy = new FileNamePolicy { MaxFileNameLength = 9, ReplaceInvalidChars = false };

        Assert.Equal((true, "evil.bat"), policy.ValidateAndNormalize("evil.bat\nx"));
    }

    [Theory]
    [InlineData("[a-z]", "abc")]
    [InlineData("", "abc")]
    [InlineData("^a|b$", "abc")]
    public void Rejects_Name_When_Pattern_Does_Not_Cover_The_Whole_Name(string pattern, string fileName)
    {
        var policy = new FileNamePolicy { AllowedPattern = pattern, ReplaceInvalidChars = false };

        Assert.False(policy.ValidateAndNormalize(fileName).isValid);
    }

    [Fact]
    public void Throws_For_Invalid_Pattern()
    {
        var policy = new FileNamePolicy { AllowedPattern = "a)|(b" };

        Assert.ThrowsAny<ArgumentException>(() => policy.ValidateAndNormalize("abc"));
    }

    [Fact]
    public void Throws_For_Null_Pattern()
    {
        var policy = new FileNamePolicy { AllowedPattern = null! };

        Assert.Throws<ArgumentNullException>(() => policy.ValidateAndNormalize("abc"));
    }
}
