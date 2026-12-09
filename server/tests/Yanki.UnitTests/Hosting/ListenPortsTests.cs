using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Server.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// M4 (m4-bind-refused): the doctor's <c>listen-ports</c> verdict and the reading of netsh's port lists. The lists are read by
/// their numbers, dash rule, colons and <c>*</c> only: the samples carry words of another language on purpose. The ranges are
/// invented (no machine's real list).
/// </summary>
public sealed class ListenPortsTests
{
    private static readonly ListenPoint Client = new(8443, "Yanki:Server:Urls entry 'https://+:8443'", Mesh: false);

    private static readonly ListenPoint MeshPoint = new(61050, "Yanki:Cluster:MeshPort 61050", Mesh: true);

    private static readonly PortRangeReading Ranges = new(
        [new PortRange(5995, 5995), new PortRange(62000, 62059, Administered: true), new PortRange(61001, 61100)],
        [new PortRange(49152, 65535)],
        Problem: null);

    [Fact]
    public void A_port_in_a_range_Windows_reserved_is_an_error_naming_the_range()
    {
        DoctorResult result = ListenPortsDoctorCheck.Judge([Client, MeshPoint], Ranges, []);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains("TCP 61050 (Yanki:Cluster:MeshPort 61050) lies in the range 61001-61100", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_port_in_the_dynamic_range_is_a_warning_and_an_administrators_exclusion_is_fine()
    {
        var dynamic = new ListenPoint(60000, "--urls entry 'https://+:60000'", Mesh: false);
        var own = new ListenPoint(62010, "Yanki:Cluster:MeshPort 62010", Mesh: true);
        var details = new Dictionary<string, string>(StringComparer.Ordinal);

        DoctorResult result = ListenPortsDoctorCheck.Judge([Client, dynamic, own], Ranges, details);

        Assert.Equal(DoctorSeverity.Warning, result.Severity);
        Assert.Contains("TCP 60000 (--urls entry 'https://+:60000') inside Windows' dynamic port range (49152-65535)", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("62010", result.Message, StringComparison.Ordinal);
        Assert.Equal("reserved by an administrator (62000-62059)", details["mesh:62010"]);
        Assert.Equal("outside the dynamic range", details["client:8443"]);

        Assert.Equal(DoctorSeverity.Ok, ListenPortsDoctorCheck.Judge([Client], Ranges, []).Severity);
    }

    [Fact]
    public void Ranges_that_could_not_be_read_are_a_warning_never_a_pass()
    {
        DoctorResult result = ListenPortsDoctorCheck.Judge([Client], PortRangeReading.Failed("netsh could not be run"), []);

        Assert.Equal(DoctorSeverity.Warning, result.Severity);
        Assert.Contains("not judged", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Netsh_lists_are_read_by_their_numbers_and_an_unknown_shape_is_no_list()
    {
        const string excluded = "\r\nProtokol tcp Bağlantı Noktası Dışlama Aralıkları\r\n\r\nBaşlangıç    Bitiş\r\n----------    --------\r\n" +
            "      5995        5995\r\n     62000       62059     *\r\n\r\n* - Yönetilen bağlantı noktası dışlamaları.\r\n";
        Assert.Equal(
            [new PortRange(5995, 5995), new PortRange(62000, 62059, Administered: true)],
            NetshPortRangeReader.ParseExcluded(excluded));

        // No dash rule: not the list (an error text, another command's output), so not an empty list either.
        Assert.Null(NetshPortRangeReader.ParseExcluded("Komut bulunamadı: 12 34\r\n"));

        const string dynamicRange = "\r\nProtokol tcp Dinamik Aralık\r\n---------------------------------\r\nBaşlangıç  : 49152\r\nSayı       : 16384\r\n";
        Assert.Equal(new PortRange(49152, 65535), NetshPortRangeReader.ParseDynamic(dynamicRange));
        Assert.Null(NetshPortRangeReader.ParseDynamic("Başlangıç : 49152\r\n"));
    }

    [Fact]
    public async Task A_refused_start_still_gets_its_line_when_reading_the_ranges_runs_out_of_time()
    {
        // The reader gives up with the cancellation of the failure path's own time limit (four slow netsh calls, say): the start
        // must still end with the one line, never as a cancellation the command line would take for a clean stop (exit 0).
        var refusedAt = new IPEndPoint(IPAddress.Loopback, 61050);
        var bind = new SocketException((int)SocketError.AccessDenied);
        var recorder = new ListenerBindRecorder();
        recorder.Observe(refusedAt, bind);

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(recorder)
            .AddSingleton<IPortRangeReader>(new CancelledReader())
            .AddSingleton(Options.Create(new ServerOptions { Urls = ["http://127.0.0.1:61050"] }))
            .AddSingleton(Options.Create(new ClusterOptions()))
            .AddSingleton(new HostingPlan(NodeRole.Api, MeshListener: false, MeshPort: 0))
            .BuildServiceProvider();
        await using (services)
        {
            ListenerBindRefusedException? refused = await ListenerBindReporting.TryReportAsync(services, new IOException("bind failed", bind));

            Assert.NotNull(refused);
            Assert.StartsWith(
                "Yanki cannot listen on 127.0.0.1:61050 (Yanki:Server:Urls entry 'http://127.0.0.1:61050') and does not start: Windows refused",
                refused.Message,
                StringComparison.Ordinal);
            Assert.Contains("(the reserved ranges could not be read: they were not read within 10 seconds;", refused.Message, StringComparison.Ordinal);
        }
    }

    private sealed class CancelledReader : IPortRangeReader
    {
        public Task<PortRangeReading> ReadAsync(CancellationToken cancellationToken) =>
            throw new OperationCanceledException(cancellationToken);
    }
}
