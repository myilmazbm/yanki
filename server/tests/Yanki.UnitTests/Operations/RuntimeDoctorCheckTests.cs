using System.Reflection;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Server.Diagnostics;

namespace Yanki.UnitTests.Operations;

/// <summary>doctor's runtime check tells two builds of one version apart; what the node stores and sends does not change.</summary>
public sealed class RuntimeDoctorCheckTests
{
    [Fact]
    public async Task The_runtime_check_names_the_installed_build_and_the_nodes_version_stays_without_it()
    {
        NodeInfo node = NodeInfo.Create(new NodeOptions { Id = "node-1", Roles = "api" }, TimeProvider.System);

        DoctorResult result = await new RuntimeDoctorCheck(node).RunAsync(CancellationToken.None);

        string? build = Assembly.GetEntryAssembly()!.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.False(string.IsNullOrWhiteSpace(build));
        IReadOnlyDictionary<string, string> details = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(result.Details);
        Assert.Equal(build, details["installedBuild"]);
        Assert.Equal(build.Split('+')[0], node.Version);
        Assert.Equal(node.Version, details["yankiVersion"]);
    }
}
