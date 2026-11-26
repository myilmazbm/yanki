using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Yanki.IntegrationTests.Identity.SignIn;

/// <summary>One HTTP/1.1 response read by <see cref="RawHttpsConnection"/>.</summary>
internal sealed record RawHttpResponse(int StatusCode, IReadOnlyList<KeyValuePair<string, string>> Headers, string Body)
{
    public IEnumerable<string> Values(string name) =>
        Headers.Where(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value);
}

/// <summary>
/// A single kept-alive TLS connection that sends exactly the HTTP/1.1 requests it is told to: the
/// Negotiate tests need control over the <c>Authorization</c> header and over which connection a
/// request goes on, which <c>HttpClient</c> does not give.
/// </summary>
internal sealed class RawHttpsConnection : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly SslStream _tls;
    private readonly string _host;

    private RawHttpsConnection(TcpClient tcp, SslStream tls, string host)
    {
        _tcp = tcp;
        _tls = tls;
        _host = host;
    }

    public static async Task<RawHttpsConnection> OpenAsync(Uri baseAddress, string certificateThumbprint)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, baseAddress.Port);
        var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = baseAddress.Host,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && string.Equals(certificate.GetCertHashString(), certificateThumbprint, StringComparison.OrdinalIgnoreCase),
        });
        return new RawHttpsConnection(tcp, tls, baseAddress.Authority);
    }

    public async Task<RawHttpResponse> PostAsync(string path, string? authorization = null)
    {
        var request = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"POST {path} HTTP/1.1\r\nHost: {_host}\r\nContent-Length: 0\r\n");
        if (authorization is not null)
        {
            request.Append(CultureInfo.InvariantCulture, $"Authorization: {authorization}\r\n");
        }

        await _tls.WriteAsync(Encoding.ASCII.GetBytes(request.Append("\r\n").ToString()));
        await _tls.FlushAsync();

        string[] status = (await ReadLineAsync()).Split(' ', 3);
        var headers = new List<KeyValuePair<string, string>>();
        for (string line = await ReadLineAsync(); line.Length > 0; line = await ReadLineAsync())
        {
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }

        var response = new RawHttpResponse(int.Parse(status[1], CultureInfo.InvariantCulture), headers, string.Empty);
        byte[] body;
        if (response.Values("Transfer-Encoding").Any(v => v.Contains("chunked", StringComparison.OrdinalIgnoreCase)))
        {
            using var chunks = new MemoryStream();
            for (int size = ParseChunkSize(await ReadLineAsync()); size > 0; size = ParseChunkSize(await ReadLineAsync()))
            {
                chunks.Write(await ReadExactlyAsync(size));
                await ReadLineAsync();
            }

            await ReadLineAsync();
            body = chunks.ToArray();
        }
        else
        {
            string? length = response.Values("Content-Length").FirstOrDefault();
            body = await ReadExactlyAsync(length is null ? 0 : int.Parse(length, CultureInfo.InvariantCulture));
        }

        return response with { Body = Encoding.UTF8.GetString(body) };
    }

    public async ValueTask DisposeAsync()
    {
        await _tls.DisposeAsync();
        _tcp.Dispose();
    }

    private static int ParseChunkSize(string line) =>
        int.Parse(line.Split(';')[0].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private async Task<byte[]> ReadExactlyAsync(int count)
    {
        byte[] buffer = new byte[count];
        await _tls.ReadExactlyAsync(buffer);
        return buffer;
    }

    private async Task<string> ReadLineAsync()
    {
        var line = new StringBuilder();
        byte[] one = new byte[1];
        while (true)
        {
            await _tls.ReadExactlyAsync(one);
            if (one[0] == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)one[0]);
        }
    }
}
