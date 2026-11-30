using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Hosting;
using Yanki.Server;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The one way a test raises the announced feature level (P1; m3-contracts-seams fix round): it replaces the
/// <see cref="NodeFeatureLevel"/> that <c>Modules.AddModules</c> registered with <see cref="NodeFeatureLevel.Current"/>.
/// Every wave-1 package uses this helper, so all of them raise it the same way.
/// </summary>
internal static class FeatureLevelTestHost
{
    /// <summary>A host of <paramref name="factory"/> that announces <paramref name="level"/>.</summary>
    public static WebApplicationFactory<Program> WithFeatureLevel(this WebApplicationFactory<Program> factory, int level) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => UseFeatureLevel(services, level)));

    /// <summary>For hosts built without the factory: replaces the registered level with <paramref name="level"/>.</summary>
    public static void UseFeatureLevel(IServiceCollection services, int level)
    {
        services.RemoveAll<NodeFeatureLevel>();
        services.AddSingleton(new NodeFeatureLevel(level));
    }
}
