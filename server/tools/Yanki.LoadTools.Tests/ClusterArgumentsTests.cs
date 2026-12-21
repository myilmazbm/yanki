using Yanki.Cluster;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The drill's recorded command (docs/m5-measurements.md section 14, step d2) gives <c>--mesh-faults</c> as a bare flag,
/// last or followed by another option; outside the flag set it failed ("Missing value") or swallowed the next option.
/// </summary>
public sealed class ClusterArgumentsTests
{
    [Theory]
    [InlineData("drill", "--steps", "d2", "--mesh-faults")]
    [InlineData("drill", "--mesh-faults", "--users", "400", "--steps", "d2")]
    public void MeshFaultsIsAFlag(params string[] args)
    {
        using var error = new StringWriter();
        ClusterArguments? parsed = ClusterArguments.Parse(args, error);

        Assert.NotNull(parsed);
        Assert.Equal(string.Empty, error.ToString());
        Assert.True(parsed.Has("--mesh-faults"));
        Assert.Equal("d2", parsed.String("--steps"));
        Assert.Empty(parsed.Positional);
        Assert.DoesNotContain(parsed.Unused(), name => name != "--users");
    }
}
