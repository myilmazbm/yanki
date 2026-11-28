using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// A server frame encoded once (plan T5): the exact UTF-8 proto3-JSON text every recipient receives,
/// shared by all of them and written to sockets unchanged. Local delivery and the mesh carry the same
/// bytes (<c>Publish.payload</c>); a receiving node never re-encodes. Immutable; the bytes are owned by
/// the instance (not pooled, because the lifetime is shared).
/// </summary>
/// <remarks>
/// <c>Protocol.FrameCodec.FormatServerFrame</c> and <c>Protocol.ServerFrames.TypeTag</c> (m2-hub-inbound's
/// folder) are part of this frozen surface: their signatures and output stay as they are; their bodies may
/// change. Frames of chat events are built with <see cref="ChatFrames"/>.
/// </remarks>
public sealed class EncodedFrame
{
    private EncodedFrame(ReadOnlyMemory<byte> utf8, string typeTag, bool ephemeral)
    {
        Utf8 = utf8;
        TypeTag = typeTag;
        Ephemeral = ephemeral;
    }

    /// <summary>The frame text, UTF-8.</summary>
    public ReadOnlyMemory<byte> Utf8 { get; }

    /// <summary>The frame type as the <c>type</c> metric tag (<see cref="ServerFrames.TypeTag(ServerFrame)"/>).</summary>
    public string TypeTag { get; }

    /// <summary>Dropped first under backpressure (typing, presence transitions).</summary>
    public bool Ephemeral { get; }

    /// <summary>Encodes <paramref name="frame"/> with the protocol's formatter (<see cref="FrameCodec"/>).</summary>
    public static EncodedFrame Encode(ServerFrame frame, bool ephemeral = false)
    {
        ArgumentNullException.ThrowIfNull(frame);
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(frame);
        return new EncodedFrame(payload.Span.ToArray(), ServerFrames.TypeTag(frame), ephemeral);
    }

    /// <summary>
    /// Wraps bytes that already are an encoded frame (a mesh <c>Publish.payload</c>). The caller hands the
    /// memory over and must not change it afterwards.
    /// </summary>
    public static EncodedFrame FromUtf8(ReadOnlyMemory<byte> utf8, string typeTag, bool ephemeral)
    {
        ArgumentNullException.ThrowIfNull(typeTag);
        return new EncodedFrame(utf8, typeTag, ephemeral);
    }
}
