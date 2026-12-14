using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.ContractTests.Flows.Runner;
using Yanki.Core.Hosting;
using Yanki.Server.CallJobs;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// M5 (m5-integration; docs/protocol.md "M5 ekleri", the runners' hooks): the product registers the call jobs, and the
/// flows' host removes their worker, so that no ring ends by the clock and no re-announcement arrives during a flow.
/// </summary>
public sealed class FlowCallsTests
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    [Fact]
    public void The_flows_host_does_not_run_the_call_jobs()
    {
        var services = new ServiceCollection();
        services.AddYankiCallJobs();
        Assert.Contains(services, IsCallJobsWorker);

        FlowCalls.Configure(services, FlowFixtureParser.Load(FixturesRoot, "m5_call_decline"));

        Assert.DoesNotContain(services, IsCallJobsWorker);
    }

    private static bool IsCallJobsWorker(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IHostedService)
        && descriptor.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<CallJobsWorker>);
}
