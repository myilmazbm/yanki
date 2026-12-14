using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Push;
using Yanki.Push.Sender;

namespace Yanki.TestNode;

/// <summary>
/// M5's push load measurement (<c>--testnode-push off|measure</c>, <c>--testnode-push-dump &lt;file&gt;</c>; m5-push-finish).
/// With <c>measure</c> the node's web push key is a pair made in memory for this process (<see cref="FakeWebPushKeyStore"/>,
/// never stored) and its one transport is <see cref="Sink"/>, which accepts every request and drops it inside this
/// process: nothing leaves the node, yet every push the rule decides is encrypted (RFC 8291), signed (RFC 8292) and handed
/// over exactly as it would go to the relay. The sink counts what it was handed (the sender's work, not the rule's
/// decisions), checks every request's shape, verifies every distinct signature, and opens one body in
/// <see cref="OpenEvery"/> with the subscribers' key the cluster tool made for the run (<c>--testnode-push-subscriber</c>), so
/// the record shows that the bodies really were encrypted. With <c>off</c> nothing is replaced. Either way the process's own
/// processor time is sampled once a second with the sink's count, and the meter <c>Yanki.Push</c> is collected; all of it is
/// written when the node has stopped (<c>yanki-testnode-push/1</c>). No endpoint, key or identifier is written.
/// </summary>
internal sealed class PushMeasurement : IDisposable
{
    /// <summary>One body in this many is opened with the subscribers' key.</summary>
    public const int OpenEvery = 100;

    private readonly MeterListener _listener = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, double> _counters = new(StringComparer.Ordinal);
    private readonly List<(DateTime Utc, double CpuMs, long Requests)> _samples = [];
    private readonly Timer _timer;
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly Process _self = Process.GetCurrentProcess();

    public PushMeasurement(string mode, string? subscriberKeyFile)
    {
        Mode = mode;
        Sink = mode == "measure" ? new Sink(subscriberKeyFile is null ? null : SubscriberKey.Read(subscriberKeyFile)) : null;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Yanki.Push.PushMetrics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
        _timer = new Timer(static state => ((PushMeasurement)state!).Sample(), this, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    public string Mode { get; }

    /// <summary>The transport of <c>measure</c>; null with <c>off</c>.</summary>
    public Sink? Sink { get; }

    /// <summary>Replaces the key store and the transport (<c>measure</c> only); the product's registrations are already in.</summary>
    public void Register(IServiceCollection services)
    {
        if (Sink is null)
        {
            return;
        }

        var keys = new FakeWebPushKeyStore();
        Sink.UseKey(keys);
        services.RemoveAll<IWebPushKeyStore>();
        services.AddSingleton<IWebPushKeyStore>(keys);
        services.RemoveAll<IPushTransport>();
        services.AddSingleton<IPushTransport>(Sink);
    }

    /// <summary>Writes the record (<c>yanki-testnode-push/1</c>).</summary>
    public void Write(string path)
    {
        Sample();
        using FileStream file = File.Create(path);
        using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
        lock (_gate)
        {
            json.WriteStartObject();
            json.WriteString("format", "yanki-testnode-push/1");
            json.WriteString("mode", Mode);
            json.WriteString("startedUtc", _startedUtc);
            json.WriteString("writtenUtc", DateTime.UtcNow);
            json.WriteNumber("processorCount", Environment.ProcessorCount);
            Sink?.Write(json);
            json.WriteStartObject("counters");
            foreach ((string key, double value) in _counters.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                json.WriteNumber(key, value);
            }

            json.WriteEndObject();
            json.WriteString("samplesColumns", "utc, processCpuMs, sinkRequests");
            json.WriteStartArray("samples");
            foreach ((DateTime utc, double cpu, long requests) in _samples)
            {
                json.WriteStartArray();
                json.WriteStringValue(utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                json.WriteNumberValue(Math.Round(cpu, 1));
                json.WriteNumberValue(requests);
                json.WriteEndArray();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer.Dispose();
        _listener.Dispose();
        _self.Dispose();
    }

    private void Sample()
    {
        _self.Refresh();
        double cpu = _self.TotalProcessorTime.TotalMilliseconds;
        long requests = Sink?.Requests ?? 0;
        lock (_gate)
        {
            _samples.Add((DateTime.UtcNow, cpu, requests));
        }
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string key = instrument.Name;
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            key += string.Create(CultureInfo.InvariantCulture, $"|{tag.Key}={tag.Value}");
        }

        lock (_gate)
        {
            if (instrument is Histogram<double> or Histogram<long>)
            {
                _counters[key + "|count"] = _counters.GetValueOrDefault(key + "|count") + 1;
                _counters[key + "|sum"] = _counters.GetValueOrDefault(key + "|sum") + value;
            }
            else
            {
                _counters[key] = _counters.GetValueOrDefault(key) + value;
            }
        }
    }
}

/// <summary>The subscribers' key of a run (one P-256 pair and one authentication secret for every seeded subscription).</summary>
internal sealed record SubscriberKey(ECDiffieHellman Key, byte[] Auth)
{
    /// <summary>Reads the file the cluster tool wrote: line 1 the PKCS#8 private key, line 2 the secret, both base64url.</summary>
    public static SubscriberKey Read(string path)
    {
        string[] lines = File.ReadAllLines(path);
        var key = ECDiffieHellman.Create();
        key.ImportPkcs8PrivateKey(Base64Url.DecodeFromChars(lines[0].Trim()), out _);
        return new SubscriberKey(key, Base64Url.DecodeFromChars(lines[1].Trim()));
    }
}

/// <summary>
/// The transport of the measurement: answers <c>201</c> to every request at once and drops it in the process. Counts the
/// requests, their body lengths, the requests whose shape is a web push's (an <c>aes128gcm</c> header naming a 65-byte
/// key, record size 4096; <c>Authorization: vapid t=…, k=…</c>; a 32-character topic), verifies the ES256 signature of
/// every distinct token with the in-memory public key, and opens one body in <see cref="PushMeasurement.OpenEvery"/>.
/// </summary>
internal sealed class Sink : IPushTransport
{
    private static readonly byte[] KeyInfoLabel = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    private readonly SubscriberKey? _subscriber;
    private readonly ConcurrentDictionary<int, long> _lengths = new();
    private readonly ConcurrentDictionary<string, bool> _tokens = new(StringComparer.Ordinal);
    private FakeWebPushKeyStore? _keys;
    private long _requests;
    private long _bytes;
    private long _wellFormed;
    private long _opened;
    private long _openFailed;
    private long _payloadKinds;
    private long _badSignatures;

    public Sink(SubscriberKey? subscriber) => _subscriber = subscriber;

    public long Requests => Interlocked.Read(ref _requests);

    public void UseKey(FakeWebPushKeyStore keys) => _keys = keys;

    /// <inheritdoc />
    public async Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        long n = Interlocked.Increment(ref _requests);
        ReadOnlySpan<byte> body = request.Body.Span;
        Interlocked.Add(ref _bytes, body.Length);
        _lengths.AddOrUpdate(body.Length, 1, static (_, c) => c + 1);

        string? authorization = Header(request, PushHeader.Authorization);
        string? topic = Header(request, PushHeader.Topic);
        bool shape = body.Length > 86 && body[20] == 65 && BinaryPrimitives.ReadUInt32BigEndian(body[16..20]) == 4096
            && Header(request, PushHeader.ContentEncoding) == "aes128gcm"
            && authorization is not null && authorization.StartsWith("vapid t=", StringComparison.Ordinal)
            && topic is { Length: 32 };
        if (shape)
        {
            Interlocked.Increment(ref _wellFormed);
        }

        if (authorization is not null && !_tokens.ContainsKey(authorization) && _keys is not null)
        {
            byte[]? publicKey = await _keys.GetPublicKeyAsync(cancellationToken);
            bool valid = publicKey is not null && VerifyToken(authorization, publicKey);
            if (_tokens.TryAdd(authorization, valid) && !valid)
            {
                Interlocked.Increment(ref _badSignatures);
            }
        }

        if (_subscriber is not null && n % PushMeasurement.OpenEvery == 1)
        {
            byte[]? plain = Open(request.Body.ToArray(), _subscriber);
            if (plain is null)
            {
                Interlocked.Increment(ref _openFailed);
            }
            else
            {
                Interlocked.Increment(ref _opened);
                if (KnownKind(plain))
                {
                    Interlocked.Increment(ref _payloadKinds);
                }
            }
        }

        return PushDelivery.Answered(201);
    }

    public void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject("sink");
        json.WriteNumber("requests", Requests);
        json.WriteNumber("bodyBytes", Interlocked.Read(ref _bytes));
        json.WriteNumber("wellFormed", Interlocked.Read(ref _wellFormed));
        json.WriteNumber("distinctTokens", _tokens.Count);
        json.WriteNumber("tokensWithBadSignature", Interlocked.Read(ref _badSignatures));
        json.WriteNumber("openEvery", PushMeasurement.OpenEvery);
        json.WriteNumber("opened", Interlocked.Read(ref _opened));
        json.WriteNumber("openedWithKnownKind", Interlocked.Read(ref _payloadKinds));
        json.WriteNumber("openFailed", Interlocked.Read(ref _openFailed));
        json.WriteStartObject("bodyLengths");
        foreach ((int length, long count) in _lengths.OrderBy(static p => p.Key))
        {
            json.WriteNumber(length.ToString(CultureInfo.InvariantCulture), count);
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static bool KnownKind(byte[] plain)
    {
        try
        {
            using JsonDocument payload = JsonDocument.Parse(plain);
            return payload.RootElement.TryGetProperty("kind", out JsonElement kind) && kind.GetString() is "message" or "missed_call" or "incoming_call";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Header(PushRequest request, PushHeader name)
    {
        foreach (PushHeaderValue header in request.Headers)
        {
            if (header.Name == name)
            {
                return header.Value;
            }
        }

        return null;
    }

    /// <summary>RFC 8292 §2: <c>vapid t=&lt;jwt&gt;, k=&lt;key&gt;</c>; the key must be the node's, the ES256 signature valid.</summary>
    private static bool VerifyToken(string authorization, byte[] publicKey)
    {
        int comma = authorization.IndexOf(", k=", StringComparison.Ordinal);
        if (comma < 0 || authorization[(comma + 4)..] != Base64Url.EncodeToString(publicKey))
        {
            return false;
        }

        string jwt = authorization["vapid t=".Length..comma];
        int last = jwt.LastIndexOf('.');
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..65] },
        });
        return last > 0 && key.VerifyData(Encoding.ASCII.GetBytes(jwt[..last]), Base64Url.DecodeFromChars(jwt.AsSpan(last + 1)), HashAlgorithmName.SHA256);
    }

    /// <summary>The user agent's side of RFC 8291 (one record), written here independently of the product's code.</summary>
    private static byte[]? Open(byte[] body, SubscriberKey subscriber)
    {
        try
        {
            byte[] salt = body[..16];
            byte[] senderKey = body[21..86];
            ECParameters own = subscriber.Key.ExportParameters(false);
            byte[] receiverKey = [0x04, .. own.Q.X!, .. own.Q.Y!];
            using var sender = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = senderKey[1..33], Y = senderKey[33..65] },
            });
            byte[] secret = subscriber.Key.DeriveRawSecretAgreement(sender.PublicKey);
            byte[] ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, subscriber.Auth, [.. KeyInfoLabel, .. receiverKey, .. senderKey]);
            byte[] cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, CekInfo);
            byte[] nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, NonceInfo);
            int length = body.Length - 86 - 16;
            byte[] record = new byte[length];
            using (var aes = new AesGcm(cek, 16))
            {
                aes.Decrypt(nonce, body.AsSpan(86, length), body.AsSpan(86 + length, 16), record);
            }

            int end = record.AsSpan().TrimEnd((byte)0).Length - 1;
            return end >= 0 && record[end] == 0x02 ? record[..end] : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
