using System.Text.RegularExpressions;
using Yanki.Search.Analysis;

namespace Yanki.Search.Tests;

/// <summary>P18 (d): yanki.exe never runs with invariant globalization (the Turkish lower-casing needs the culture).</summary>
public sealed partial class GlobalizationTests
{
    [Fact]
    public void No_server_project_turns_on_invariant_globalization_and_the_culture_check_passes_here()
    {
        string server = ServerDirectory();
        string[] files =
        [
            .. Directory.EnumerateFiles(Path.Combine(server, "src"), "*.csproj", SearchOption.AllDirectories),
            .. Directory.EnumerateFiles(Path.Combine(server, "src"), "runtimeconfig.template.json", SearchOption.AllDirectories),
            .. Directory.EnumerateFiles(server, "Directory.*.props", SearchOption.TopDirectoryOnly),
        ];
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.DoesNotMatch(InvariantOn(), File.ReadAllText(file)));

        TurkishCulture.EnsureAvailable();
    }

    private static string ServerDirectory()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Yanki.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("The server directory (Yanki.slnx) was not found above the test binaries.");
    }

    [GeneratedRegex(@"InvariantGlobalization\s*>\s*true|""System\.Globalization\.Invariant""\s*:\s*true", RegexOptions.IgnoreCase)]
    private static partial Regex InvariantOn();
}
