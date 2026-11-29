using System.Buffers.Binary;

namespace Yanki.Core.Ids;

/// <summary>
/// The process's single monotonic UUIDv7 source (RFC 9562; docs/protocol.md "Mesh (M2)"). Every UUIDv7 whose time
/// another node relies on comes from here: message ids, event ids (<c>ServerFrame.id</c>, <c>Publish.event_id</c>)
/// and the node incarnation (<c>NodeHello.incarnation</c>). The catch-up bounds taken from those ids assume that a
/// node's id clock never goes back; <see cref="Guid.CreateVersion7()"/> alone does not guarantee that.
/// </summary>
/// <remarks>
/// <para>
/// Rule: the time of an id is max(time of the previous id, now), so a backward step of the wall clock stalls the
/// id time until the clock catches up instead of moving it back. Ids made within the same millisecond are ordered
/// by a 12-bit counter in <c>rand_a</c> (RFC 9562 §6.2, method 1), started at a random value below 2048 at every
/// new millisecond; when it runs out (after at least 2048 ids in one millisecond) the id time moves one
/// millisecond ahead of the clock. Each id is strictly greater than every id made before it in this process,
/// both in RFC byte order and by <see cref="Guid.CompareTo(Guid)"/>. The remaining 62 bits are random.
/// </para>
/// <para>
/// There is one instance per process, <see cref="Shared"/>; DI registers that same instance
/// (<see cref="IdServiceCollectionExtensions.AddYankiIds"/>), and code that cannot take a dependency uses
/// <see cref="Shared"/> directly. A second source would break the rule, which is why the constructor is internal
/// (tests only). Thread-safe: one short lock per id.
/// </para>
/// </remarks>
public sealed class UuidV7
{
    private const int CounterMax = 0xFFF;
    private const int CounterSeedLimit = 0x800;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private long _lastMs = long.MinValue;
    private int _counter;

    internal UuidV7(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>The process-wide source, on the system clock.</summary>
    public static UuidV7 Shared { get; } = new(TimeProvider.System);

    /// <summary>Makes the next id: later than every id this source made before.</summary>
    public Guid Next()
    {
        long now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        long ms;
        int counter;
        lock (_gate)
        {
            if (now > _lastMs)
            {
                _lastMs = now;
                _counter = Random.Shared.Next(CounterSeedLimit);
            }
            else if (_counter < CounterMax)
            {
                _counter++;
            }
            else
            {
                _lastMs++;
                _counter = Random.Shared.Next(CounterSeedLimit);
            }

            ms = _lastMs;
            counter = _counter;
        }

        Span<byte> bytes = stackalloc byte[16];
        Guid.NewGuid().TryWriteBytes(bytes, bigEndian: true, out _);
        bytes[0] = (byte)(ms >> 40);
        bytes[1] = (byte)(ms >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[2..], (uint)ms);
        bytes[6] = (byte)(0x70 | (counter >> 8));
        bytes[7] = (byte)counter;
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>The time inside a UUIDv7 (its 48-bit Unix millisecond field), for example of an <c>event_id</c>.</summary>
    public static DateTimeOffset TimeOf(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        long ms = ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | BinaryPrimitives.ReadUInt32BigEndian(bytes[2..]);
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
