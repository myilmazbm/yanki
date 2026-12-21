using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Yanki.Cluster.V1;

namespace Yanki.TestNode;

/// <summary>
/// M5 (m5-measure-load, P39 b): what the mesh link carries in a reconnect wave, counted inside the node:
/// <c>--testnode-mesh-dump &lt;file&gt;</c>. The product's mesh has a test seam for fault injection that its writer calls
/// for every frame it takes off a peer's queue, before the write (<c>MeshFaults.DropOutgoing</c>; null in production);
/// the probe sets it, never drops a frame, and counts per peer and per frame body the frames and their protobuf bytes
/// (<see cref="Google.Protobuf.IMessage.CalculateSize"/>: the frame's own encoding, without HTTP/2 and TLS framing), and
/// the peer queue's depth (<c>MeshLink.Queued</c>, the number the 16,384 limit is checked against) as the writer sees it
/// at each take: the largest value, and a per-100-ms timeline of the largest value and the bytes. The seam and the
/// queue's counter are internal to <c>Yanki.Realtime</c>, which the test node may not see; they are reached by
/// reflection, read only, once per frame. Nothing about users, sessions or addresses is counted. Written when the node
/// has stopped.
/// </summary>
internal sealed class MeshMeasurement
{
    private const int BucketMs = 100;
    private readonly ConcurrentDictionary<string, PeerCounts> _peers = new(StringComparer.Ordinal);
    private readonly long _origin = Stopwatch.GetTimestamp();
    private readonly DateTime _originUtc = DateTime.UtcNow;
    private object? _peerMap;
    private FieldInfo? _linkField;
    private PropertyInfo? _queuedProperty;
    private string _state = "not attached";

    /// <summary>Adds the hosted service that attaches the probe once the mesh exists.</summary>
    public void Register(IServiceCollection services) =>
        services.AddHostedService(sp => new Attach(this, sp));

    /// <summary>Writes the counts (<c>yanki-testnode-mesh/1</c>).</summary>
    public void Write(string path)
    {
        using FileStream file = File.Create(path);
        using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("format", "yanki-testnode-mesh/1");
        json.WriteString("state", _state);
        json.WriteString("originUtc", _originUtc);
        json.WriteNumber("bucketMs", BucketMs);
        json.WriteString("bytes", "protobuf size of each MeshFrame taken off the peer queue by the link's writer (no HTTP/2 or TLS framing)");
        json.WriteStartArray("peers");
        foreach ((string peer, PeerCounts counts) in _peers.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            json.WriteStartObject();
            json.WriteString("peer", peer);
            json.WriteNumber("frames", counts.Frames);
            json.WriteNumber("bytes", counts.Bytes);
            json.WriteNumber("maxQueued", counts.MaxQueued);
            json.WriteStartObject("byBody");
            foreach ((string body, long[] value) in counts.ByBody.OrderBy(static b => b.Key, StringComparer.Ordinal))
            {
                json.WriteStartObject(body);
                json.WriteNumber("frames", value[0]);
                json.WriteNumber("bytes", value[1]);
                json.WriteEndObject();
            }

            json.WriteEndObject();
            WriteTimeline(json, "bytesTimeline", counts.BytesTimeline);
            WriteTimeline(json, "maxQueuedTimeline", counts.QueuedTimeline);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteTimeline(Utf8JsonWriter json, string name, ConcurrentDictionary<int, long> timeline)
    {
        int last = timeline.Keys.DefaultIfEmpty(-1).Max();
        json.WriteStartArray(name);
        for (int b = 0; b <= last; b++)
        {
            json.WriteNumberValue(timeline.GetValueOrDefault(b));
        }

        json.WriteEndArray();
    }

    private bool OnFrame(string peer, MeshFrame frame)
    {
        int size = frame.CalculateSize();
        int queued = QueuedOf(peer);
        int bucket = (int)(Stopwatch.GetElapsedTime(_origin).TotalMilliseconds / BucketMs);
        PeerCounts counts = _peers.GetOrAdd(peer, static _ => new PeerCounts());
        Interlocked.Increment(ref counts.Frames);
        Interlocked.Add(ref counts.Bytes, size);
        long[] body = counts.ByBody.GetOrAdd(frame.BodyCase.ToString(), static _ => new long[2]);
        Interlocked.Increment(ref body[0]);
        Interlocked.Add(ref body[1], size);
        counts.BytesTimeline.AddOrUpdate(bucket, size, (_, n) => n + size);
        counts.QueuedTimeline.AddOrUpdate(bucket, queued, (_, n) => Math.Max(n, queued));
        long max;
        while (queued > (max = Interlocked.Read(ref counts.MaxQueued)) && Interlocked.CompareExchange(ref counts.MaxQueued, queued, max) != max)
        {
        }

        return false;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A diagnostic read never disturbs the writer: an unreadable depth counts as -1.")]
    private int QueuedOf(string peer)
    {
        try
        {
            if (_peerMap is IDictionary map && map[peer] is { } meshPeer && _linkField!.GetValue(meshPeer) is { } link)
            {
                return (int)_queuedProperty!.GetValue(link)!;
            }
        }
        catch (Exception)
        {
            // The peer map changed under the read (links are added and dropped rarely): this frame's depth is unknown.
        }

        return -1;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The probe is diagnostic: when it cannot attach, the node runs on and the dump says why.")]
    private void AttachTo(IServiceProvider services)
    {
        try
        {
            Type? meshNodeType = typeof(Yanki.Realtime.Contracts.IClusterBus).Assembly.GetType("Yanki.Realtime.Cluster.MeshNode")
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(static a => a.GetType("Yanki.Realtime.Cluster.MeshNode")).FirstOrDefault(static t => t is not null);
            object? node = meshNodeType is null ? null : services.GetService(meshNodeType);
            if (node is null)
            {
                _state = "no mesh on this node (Yanki:Cluster:Enabled is false)";
                return;
            }

            Assembly realtime = node.GetType().Assembly;
            Type faultsType = realtime.GetType("Yanki.Realtime.Cluster.MeshFaults", throwOnError: true)!;
            object faults = Activator.CreateInstance(faultsType, nonPublic: true)!;
            faultsType.GetProperty("DropOutgoing")!.SetValue(faults, new Func<string, MeshFrame, bool>(OnFrame));
            const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _peerMap = node.GetType().GetField("_peers", Instance)!.GetValue(node);
            Type peerType = realtime.GetType("Yanki.Realtime.Cluster.MeshPeer", throwOnError: true)!;
            _linkField = peerType.GetField("Link", Instance)!;
            _queuedProperty = realtime.GetType("Yanki.Realtime.Cluster.MeshLink", throwOnError: true)!.GetProperty("Queued", Instance)!;
            node.GetType().GetProperty("Faults", Instance)!.SetValue(node, faults);
            _state = string.Create(CultureInfo.InvariantCulture, $"attached at {DateTime.UtcNow:O}");
        }
        catch (Exception ex)
        {
            _state = "could not attach: " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    private sealed class PeerCounts
    {
        public long Frames;
        public long Bytes;
        public long MaxQueued;

        public ConcurrentDictionary<string, long[]> ByBody { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<int, long> BytesTimeline { get; } = new();

        public ConcurrentDictionary<int, long> QueuedTimeline { get; } = new();
    }

    /// <summary>Attaches the probe when the host starts (after the product's own services, the mesh included, exist).</summary>
    private sealed class Attach(MeshMeasurement owner, IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            owner.AttachTo(services);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
