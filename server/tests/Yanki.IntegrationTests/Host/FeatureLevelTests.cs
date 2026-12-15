using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Hosting;
using Yanki.Server;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The announced level is <see cref="NodeFeatureLevel.Current"/> (M5 since m5-level5) unless a test sets another with
/// <see cref="FeatureLevelTestHost"/> (an older node's announcement, as the M3 or M4 node of a test).
/// </summary>
public sealed class FeatureLevelTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    [Fact]
    public void The_host_announces_the_build_level_and_the_helper_sets_another()
    {
        NodeFeatureLevel build = factory.Services.GetRequiredService<NodeFeatureLevel>();
        Assert.Equal(NodeFeatureLevel.Current, build.Level);
        Assert.Equal(NodeFeatureLevel.M5, build.Level);
        Assert.True(build.AnnouncesM5);

        using WebApplicationFactory<Program> older = factory.WithFeatureLevel(NodeFeatureLevel.M4);
        NodeFeatureLevel level = older.Services.GetRequiredService<NodeFeatureLevel>();
        Assert.Equal(NodeFeatureLevel.M4, level.Level);
        Assert.True(level.AnnouncesM4);
        Assert.False(level.AnnouncesM5);
    }
}
