using Yanki.Files;

namespace Yanki.UnitTests.Files;

/// <summary>
/// An executable name that Windows still runs although it does not end in the blocked extension (K7), against the
/// policy that applies without a <c>file_policy</c> row.
/// </summary>
public sealed class FilesSettingsTests
{
    [Theory]
    [InlineData("setup.exe", true)]
    [InlineData("SETUP.EXE", true)]
    [InlineData("setup.exe.", true)]
    [InlineData("setup.exe . ", true)]
    [InlineData("setup.exe.txt", false)]
    [InlineData("exe", false)]
    [InlineData("help.chm", true)]
    [InlineData("app.appref-ms", true)]
    [InlineData("notes.pdf", false)]
    public void The_policy_blocks_by_extension_as_Windows_reads_it(string name, bool blocked)
    {
        EffectiveFilePolicy policy = EffectiveFilePolicy.Default;

        Assert.Equal(blocked, policy.IsBlocked(name));
    }
}
