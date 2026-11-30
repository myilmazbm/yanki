using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Hosting;
using Yanki.Server;

namespace Yanki.IntegrationTests.Host;

/// <summary>The announced level is <see cref="NodeFeatureLevel.Current"/> unless a test raises it with <see cref="FeatureLevelTestHost"/>.</summary>
public sealed class FeatureLevelTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    [Fact]
    public void The_host_announces_the_build_level_and_the_helper_raises_it()
    {
        Assert.Equal(NodeFeatureLevel.Current, factory.Services.GetRequiredService<NodeFeatureLevel>().Level);

        using WebApplicationFactory<Program> raised = factory.WithFeatureLevel(NodeFeatureLevel.M3);
        NodeFeatureLevel level = raised.Services.GetRequiredService<NodeFeatureLevel>();
        Assert.Equal(NodeFeatureLevel.M3, level.Level);
        Assert.True(level.AnnouncesM3);
    }
}
