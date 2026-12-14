using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Push;
using Yanki.Push.Relay;
using Yanki.Realtime.Cluster;
using Yanki.Server.Hosting;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// The push relay's pure rules (M5, T15 c): which addresses it never connects to, the mesh never accepting the relay's
/// identity, the request's bounds, and which configurations open the relay port.
/// </summary>
public sealed class PushRelayRulesTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.10.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:c0a8:0101::1", false)]
    public void The_relay_connects_to_public_addresses_only(string address, bool permitted) =>
        Assert.Equal(permitted, RelayAddressRanges.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void The_mesh_refuses_the_relays_identity_even_where_its_own_list_would_accept_it()
    {
        using X509Certificate2 relay = Create("CN=relay.corp.example");
        var mesh = new ClusterOptions { AllowedPeerThumbprints = [relay.Thumbprint], AllowedPeerSubjects = ["CN=relay.corp.example"] };

        var withRelay = new MeshPeerCertificatePolicy(
            mesh,
            TimeProvider.System,
            PushRelayPeerPolicies.RelayIdentity(new PushOptions { Relay = new PushRelayOptions { AllowedSubjects = ["cn=relay.corp.example"] } }));

        Assert.Equal(MeshPeerVerdict.AcceptedByThumbprint, new MeshPeerCertificatePolicy(mesh, TimeProvider.System).Evaluate(relay, null, SslPolicyErrors.None, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.RelayIdentity, withRelay.Evaluate(relay, null, SslPolicyErrors.None, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.RelayIdentity, withRelay.Evaluate(relay, null, SslPolicyErrors.None, MeshCertificatePurpose.Server));
    }

    [Fact]
    public void A_configuration_that_names_the_relay_as_a_mesh_peer_is_refused()
    {
        var plan = new HostingPlan(Core.Hosting.NodeRole.Api, MeshListener: true, 9443);
        var validator = new ValidatePushRelayHosting(
            plan,
            Options.Create(new ClusterOptions { AllowedPeerSubjects = ["CN=relay.corp.example, O=Example"] }),
            Options.Create(new ServerOptions()));

        ValidateOptionsResult shared = validator.Validate(null, new PushOptions { Relay = new PushRelayOptions { AllowedSubjects = ["cn=relay.corp.example,o=Example"] } });
        ValidateOptionsResult apart = validator.Validate(null, new PushOptions { Relay = new PushRelayOptions { AllowedSubjects = ["CN=relay2.corp.example"] } });

        Assert.True(shared.Failed);
        Assert.Contains("never a mesh peer", shared.FailureMessage, StringComparison.Ordinal);
        Assert.True(apart.Succeeded);
    }

    [Theory]
    [InlineData("push-relay", false, true)]
    [InlineData("all", false, false)]
    [InlineData("all", true, true)]
    [InlineData("api,worker", true, false)]
    public void Only_a_relay_only_node_or_one_that_names_its_inner_nodes_opens_the_relay_port(string roles, bool clientsListed, bool listens)
    {
        var settings = new Dictionary<string, string?> { ["Yanki:Node:Roles"] = roles };
        if (clientsListed)
        {
            settings["Yanki:Push:Relay:AllowedClientThumbprints:0"] = new string('A', 40);
        }

        HostingPlan plan = HostingPlan.From(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        Assert.Equal(listens, plan.RelayListener);
        Assert.Equal(roles == "push-relay", plan.RelayOnly);
    }

    [Fact]
    public void A_relay_only_node_without_inner_nodes_hosts_or_a_certificate_does_not_start()
    {
        var plan = new HostingPlan(Core.Hosting.NodeRole.PushRelay, MeshListener: false, 9443) { RelayListener = true };
        var validator = new ValidatePushRelayHosting(plan, Options.Create(new ClusterOptions()), Options.Create(new ServerOptions { Urls = ["http://127.0.0.1:9445"] }));

        ValidateOptionsResult result = validator.Validate(null, new PushOptions());

        Assert.True(result.Failed);
        Assert.Contains("AllowedHosts", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("AllowedClientThumbprints", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("development certificate", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("also a client port", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_request_outside_the_bounds_is_refused_by_field_and_a_header_outside_the_set_cannot_pass()
    {
        Assert.Null(PushRelayGrpcService.Check(Valid()));

        Assert.Equal("target_url", PushRelayGrpcService.Check(Valid(r => r.TargetUrl = "https://a.notify.windows.com/w#frag")));
        Assert.Equal("target_url", PushRelayGrpcService.Check(Valid(r => r.TargetUrl = "https://user:pw@a.notify.windows.com/")));
        Assert.Equal("target_url", PushRelayGrpcService.Check(Valid(r => r.TargetUrl = "https://a.notify.windows.com/" + new string('x', 2048))));
        Assert.Equal("target_url", PushRelayGrpcService.Check(Valid(r => r.TargetUrl = "https://a.notify.windows.com/ç")));
        Assert.Equal("target_url", PushRelayGrpcService.Check(Valid(r => r.TargetUrl = "/relative")));
        Assert.Equal("headers.name", PushRelayGrpcService.Check(Valid(r => r.Headers.Add(new RelayHeader { Name = (RelayHeaderName)99, Value = "x" }))));
        Assert.Equal("headers.name", PushRelayGrpcService.Check(Valid(r => r.Headers.Add(new RelayHeader { Name = RelayHeaderName.Unspecified, Value = "x" }))));
        Assert.Equal("headers.name", PushRelayGrpcService.Check(Valid(r => r.Headers.Add(new RelayHeader { Name = RelayHeaderName.Ttl, Value = "1" }))));
        Assert.Equal("headers.value", PushRelayGrpcService.Check(Valid(r => r.Headers[0].Value = "60\r\nHost: intranet")));
        Assert.Equal("body", PushRelayGrpcService.Check(Valid(r => r.Body = ByteString.CopyFrom(new byte[4097]))));
        Assert.Equal("deadline_ms", PushRelayGrpcService.Check(Valid(r => r.DeadlineMs = 0)));
        Assert.Equal("deadline_ms", PushRelayGrpcService.Check(Valid(r => r.DeadlineMs = 30_001)));

        // Scheme and port are the gate's refusals (NOT_HTTPS_443), not bounds.
        Assert.Null(PushRelayGrpcService.Check(Valid(r => r.TargetUrl = "http://a.notify.windows.com:8080/")));
    }

    [Fact]
    public void The_client_takes_an_answer_outside_HTTP_as_an_unreachable_relay_and_cuts_a_long_wait()
    {
        Assert.Equal(PushDelivery.Answered(410), PushRelayClient.FromAnswer(new PushServiceAnswer { StatusCode = 410 }));
        Assert.Equal(
            PushDelivery.Answered(503, TimeSpan.FromSeconds(30)),
            PushRelayClient.FromAnswer(new PushServiceAnswer { StatusCode = 503, RetryAfterSeconds = 30 }));
        Assert.Equal(
            PushDelivery.Answered(429, PushRelayClient.MaxRetryAfter),
            PushRelayClient.FromAnswer(new PushServiceAnswer { StatusCode = 429, RetryAfterSeconds = uint.MaxValue }));

        foreach (uint status in new[] { 0u, 99u, 600u, uint.MaxValue })
        {
            Assert.Equal(PushDelivery.Refused(PushRefusal.RelayUnreachable), PushRelayClient.FromAnswer(new PushServiceAnswer { StatusCode = status }));
        }
    }

    [Fact]
    public async Task A_channel_the_client_cannot_build_is_an_unreachable_relay_and_is_tried_again_on_the_next_push()
    {
        var options = Options.Create(new PushOptions
        {
            Enabled = true,
            AllowedHosts = ["notify.windows.com"],
            Relay = new PushRelayOptions { Url = "https://127.0.0.1:1", AllowedThumbprints = [new string('A', 40)] },
        });
        var certificate = new FailingCertificate();
        using var client = new PushRelayClient(
            options, certificate, new PushRelayPeerPolicies(options, TimeProvider.System), TimeProvider.System, NullLogger<PushRelayClient>.Instance);
        var request = new PushRequest(
            new Uri("https://db5p.notify.windows.com/w/"), [], new byte[] { 1 }, DateTimeOffset.UtcNow.AddSeconds(10));

        Assert.Equal(PushDelivery.Refused(PushRefusal.RelayUnreachable), await client.SendAsync(request, CancellationToken.None));
        Assert.Equal(PushDelivery.Refused(PushRefusal.RelayUnreachable), await client.SendAsync(request, CancellationToken.None));
        Assert.Equal(2, certificate.Calls);
    }

    private sealed class FailingCertificate : IMeshCertificateProvider
    {
        public int Calls { get; private set; }

        public X509Certificate2 GetCertificate()
        {
            Calls++;
            throw new CryptographicException("The certificate does not load.");
        }
    }

    private static PushSendRequest Valid(Action<PushSendRequest>? change = null)
    {
        var request = new PushSendRequest
        {
            TargetUrl = "https://db5p.notify.windows.com/w/?token=x",
            Body = ByteString.CopyFrom([1, 2, 3]),
            DeadlineMs = 5_000,
        };
        request.Headers.Add(new RelayHeader { Name = RelayHeaderName.Ttl, Value = "60" });
        change?.Invoke(request);
        return request;
    }

    private static X509Certificate2 Create(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(MeshPeerCertificatePolicy.ClientAuthenticationOid), new Oid(MeshPeerCertificatePolicy.ServerAuthenticationOid)],
            critical: false));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(7));
    }
}
