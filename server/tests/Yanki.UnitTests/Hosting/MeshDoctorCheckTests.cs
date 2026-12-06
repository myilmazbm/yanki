using System.Net;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Server.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// The doctor's <c>mesh</c> row knows <c>Yanki:Cluster:MeshListenAddress</c>: it names the address, refuses one no
/// network card holds with the start's own message, and asks whether the port is free where the listener binds it.
/// </summary>
public sealed class MeshDoctorCheckTests
{
    private const int Port = ClusterOptions.DefaultMeshPort;

    [Fact]
    public async Task An_address_no_network_card_holds_is_a_failed_row_with_the_message_the_start_gives()
    {
        // 192.0.2.0/24 is TEST-NET-1 (RFC 5737): never an address of a real network card.
        var check = new MeshDoctorCheck(
            new HostingPlan(NodeRole.Api, MeshListener: true, Port),
            Options.Create(new ClusterOptions { Enabled = true, MeshListenAddress = "192.0.2.77" }),
            Options.Create(new DatabaseOptions()),
            TimeProvider.System);

        DoctorResult result = await check.RunAsync(CancellationToken.None);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.StartsWith("Yanki:Cluster:MeshListenAddress '192.0.2.77' is not an address of this machine", result.Message, StringComparison.Ordinal);
        Assert.Equal("192.0.2.77", result.Details!["meshListenAddress"]);
    }

    [Fact]
    public void The_port_test_looks_where_the_listener_binds()
    {
        IPAddress address = IPAddress.Parse("10.0.0.5");
        IPAddress v6 = IPAddress.Parse("fd00::5");

        // Every address: any listener on the port is in the way.
        Assert.True(MeshDoctorCheck.IsPortTaken(null, Port, [new IPEndPoint(IPAddress.Loopback, Port)]));
        Assert.False(MeshDoctorCheck.IsPortTaken(null, Port, [new IPEndPoint(IPAddress.Any, Port + 1)]));

        // One address: that address or its family's wildcard, nothing else.
        Assert.True(MeshDoctorCheck.IsPortTaken(address, Port, [new IPEndPoint(address, Port)]));
        Assert.True(MeshDoctorCheck.IsPortTaken(address, Port, [new IPEndPoint(IPAddress.Any, Port)]));
        Assert.False(MeshDoctorCheck.IsPortTaken(address, Port, [new IPEndPoint(IPAddress.Loopback, Port), new IPEndPoint(IPAddress.IPv6Any, Port)]));
        Assert.True(MeshDoctorCheck.IsPortTaken(v6, Port, [new IPEndPoint(IPAddress.IPv6Any, Port)]));
        Assert.True(MeshDoctorCheck.IsPortTaken(v6, Port, [new IPEndPoint(v6, Port)]));
        Assert.False(MeshDoctorCheck.IsPortTaken(v6, Port, [new IPEndPoint(IPAddress.Any, Port), new IPEndPoint(IPAddress.IPv6Loopback, Port)]));
    }
}
