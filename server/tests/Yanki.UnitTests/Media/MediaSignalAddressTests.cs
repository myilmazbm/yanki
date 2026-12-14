using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Media.Proxy;

namespace Yanki.UnitTests.Media;

/// <summary>
/// T7: the signalling address a client is handed is on the binary's public origin (so the page's content security policy
/// covers it), as a WebSocket address, under <c>/media/{node}</c>; nothing for a node that is not configured or without
/// <c>PublicUrl</c>.
/// </summary>
public sealed class MediaSignalAddressTests
{
    [Fact]
    public void The_address_is_the_public_origins_websocket_address_of_a_configured_node()
    {
        Assert.Equal(new Uri("wss://chat.corp.example/media/n1"), Address("https://chat.corp.example/some/path?x=1").For("n1"));
        Assert.Equal(new Uri("wss://chat.corp.example:8443/media/n1"), Address("https://chat.corp.example:8443").For("n1"));
        Assert.Equal(new Uri("ws://chat.corp.example/media/n1"), Address("http://chat.corp.example").For("n1"));
        Assert.Null(Address("https://chat.corp.example").For("n9"));
        Assert.Null(Address(null).For("n1"));
    }

    private static MediaSignalAddress Address(string? publicUrl) => new(
        Options.Create(new ServerOptions { PublicUrl = publicUrl }),
        Options.Create(new MediaOptions { Nodes = [new MediaNodeOptions { Name = "n1", Url = "http://media-01.corp.example:7880" }] }));
}
