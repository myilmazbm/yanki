using System.Net;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Server.Hosting;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// <c>Yanki:Cluster:MeshListenAddress</c>: absent, the mesh port binds every address as before (nodes on separate
/// machines need it); given, that one address, which is also the host the node's peers dial. A value that is not one
/// address is refused at start with the setting's name.
/// </summary>
public sealed class MeshListenAddressTests
{
    private static readonly HostingPlan MeshNode = new(NodeRole.Api, MeshListener: true, ClusterOptions.DefaultMeshPort);

    [Fact]
    public void Without_the_setting_the_mesh_port_binds_every_address_and_peers_dial_the_machine_name()
    {
        var cluster = new ClusterOptions();

        Assert.Null(MeshListener.MeshAddress(cluster));
        Assert.Equal(["mesh port 9443 on every address"], MeshListener.EndpointsBeyondLoopback(["http://127.0.0.1:8080"], MeshNode, cluster));
        Assert.Equal("app-01", cluster.DialHost("app-01"));

        var loopback = new ClusterOptions { MeshListenAddress = " 127.0.0.1 " };
        Assert.Equal(IPAddress.Loopback, MeshListener.MeshAddress(loopback));
        Assert.Empty(MeshListener.EndpointsBeyondLoopback(["http://127.0.0.1:8080", "https://localhost:8443"], MeshNode, loopback));
        Assert.Equal("127.0.0.1", loopback.DialHost("app-01"));

        // Client urls read as Kestrel reads them: '+' and a host name are every address.
        Assert.Equal(
            ["client url 'https://+:8443'", "mesh port 9443 on 10.0.0.5"],
            MeshListener.EndpointsBeyondLoopback(["https://+:8443"], MeshNode, new ClusterOptions { MeshListenAddress = "10.0.0.5" }));
    }

    [Fact]
    public void An_address_no_network_card_holds_is_refused_with_the_setting_named_before_binding()
    {
        IPAddress[] machine = [IPAddress.Parse("10.0.0.5")];

        MeshListener.RequireOnThisMachine(IPAddress.Parse("10.0.0.5"), machine);
        MeshListener.RequireOnThisMachine(IPAddress.Loopback, []);
        var refused = Assert.Throws<YankiStartupException>(() => MeshListener.RequireOnThisMachine(IPAddress.Parse("10.0.0.50"), machine));
        Assert.StartsWith("Yanki:Cluster:MeshListenAddress '10.0.0.50' is not an address of this machine", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("10.0.0.5")]
    public void One_address_is_accepted(string value) =>
        Assert.True(new ValidateClusterOptions().Validate(null, new ClusterOptions { MeshListenAddress = value }).Succeeded);

    [Theory]
    [InlineData("localhost", "is not an IP address")]
    [InlineData("node1.corp.example", "is not an IP address")]
    [InlineData("10.5", "is not an IP address")]
    [InlineData("[::1]", "is not an IP address")]
    [InlineData("0.0.0.0", "names no single address")]
    [InlineData("::", "names no single address")]
    [InlineData("239.1.2.3", "broadcast or multicast")]
    [InlineData("fe80::1%3", "link-local")]
    public void Anything_but_one_address_is_refused_with_the_setting_named(string value, string reason)
    {
        var result = new ValidateClusterOptions().Validate(null, new ClusterOptions { MeshListenAddress = value });

        Assert.True(result.Failed);
        var message = Assert.Single(result.Failures!);
        Assert.StartsWith($"Yanki:Cluster:MeshListenAddress '{value}' ", message, StringComparison.Ordinal);
        Assert.Contains(reason, message, StringComparison.Ordinal);
        Assert.Contains("leave it unset to listen on every address", message, StringComparison.Ordinal);
    }
}
