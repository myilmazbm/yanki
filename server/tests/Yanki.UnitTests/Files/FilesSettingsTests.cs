using Yanki.Core.Configuration;
using Yanki.Files;

namespace Yanki.UnitTests.Files;

/// <summary>
/// Two rules whose loss would go unnoticed: AMSI's silent size limit (T13 (a)) and an executable name that Windows still
/// runs although it does not end in the blocked extension (K7).
/// </summary>
public sealed class FilesSettingsTests
{
    [Fact]
    public void While_scanning_is_on_the_file_limit_may_not_exceed_128_MiB()
    {
        var validator = new ValidateFilesOptions();

        Assert.True(validator.Validate(null, new FilesOptions { MaxFileBytes = FilesOptions.MaxScannedFileBytes }).Succeeded);
        Assert.True(validator.Validate(null, new FilesOptions { MaxFileBytes = FilesOptions.MaxScannedFileBytes + 1 }).Failed);
        Assert.True(validator.Validate(
            null,
            new FilesOptions { MaxFileBytes = FilesOptions.MaxScannedFileBytes + 1, ScanWithAmsi = false }).Succeeded);
    }

    [Theory]
    [InlineData("setup.exe", true)]
    [InlineData("SETUP.EXE", true)]
    [InlineData("setup.exe.", true)]
    [InlineData("setup.exe . ", true)]
    [InlineData("setup.exe.txt", false)]
    [InlineData("exe", false)]
    [InlineData("notes.pdf", false)]
    public void The_policy_blocks_by_extension_as_Windows_reads_it(string name, bool blocked)
    {
        EffectiveFilePolicy policy = new(
            FilesOptions.DefaultMaxFileBytes,
            EffectiveFilePolicy.ParseExtensions(FilesOptions.DefaultBlockedExtensions),
            AllowUnscannedDownload: false,
            FromDatabase: false);

        Assert.Equal(blocked, policy.IsBlocked(name));
    }
}
