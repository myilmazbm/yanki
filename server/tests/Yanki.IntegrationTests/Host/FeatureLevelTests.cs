using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Hosting;
using Yanki.Server;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The announced level is <see cref="NodeFeatureLevel.Current"/> (M4 since m4-level4) unless a test sets another with
/// <see cref="FeatureLevelTestHost"/> (an older node's announcement, as the M3 node of a test).
/// </summary>
public sealed class FeatureLevelTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    [Fact]
    public void The_host_announces_the_build_level_and_the_helper_sets_another()
    {
        NodeFeatureLevel build = factory.Services.GetRequiredService<NodeFeatureLevel>();
        Assert.Equal(NodeFeatureLevel.Current, build.Level);
        Assert.True(build.AnnouncesM4);

        using WebApplicationFactory<Program> older = factory.WithFeatureLevel(NodeFeatureLevel.M3);
        NodeFeatureLevel level = older.Services.GetRequiredService<NodeFeatureLevel>();
        Assert.Equal(NodeFeatureLevel.M3, level.Level);
        Assert.True(level.AnnouncesM3);
        Assert.False(level.AnnouncesM4);
    }
}
