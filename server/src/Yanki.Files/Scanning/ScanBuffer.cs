using System.Runtime.InteropServices;

namespace Yanki.Files.Scanning;

/// <summary>
/// One file's bytes in native memory, for a scanner that must see the whole file as ONE buffer (M4 plan T13: a detection
/// must not be split at a part border). Native, not a managed array: a 100 MiB <c>byte[]</c> would land on the large object
/// heap and stay there until a full collection; this memory is returned to the system on <see cref="Dispose"/>.
/// </summary>
/// <remarks>
/// Filled through <see cref="Write"/> from the scan job's single read (a pooled 1 MiB block at a time), so the file is read
/// once and copied once. The scanner reads it in place (<see cref="Address"/>); the files study saw AMSI add at most
/// 0.4 MiB for a 100 MiB buffer.
/// </remarks>
public sealed class ScanBuffer : IDisposable
{
    private IntPtr _pointer;

    private ScanBuffer(IntPtr pointer, long length)
    {
        _pointer = pointer;
        Length = length;
    }

    /// <summary>The largest buffer: the file limit's ceiling (<see cref="Core.Files.FileContract.MaxFileBytesCeiling"/>).</summary>
    public const long MaxLength = Core.Files.FileContract.MaxFileBytesCeiling;

    /// <summary>Length in bytes.</summary>
    public long Length { get; }

    /// <summary>Start of the buffer (valid until <see cref="Dispose"/>).</summary>
    public IntPtr Address => _pointer != IntPtr.Zero ? _pointer : throw new ObjectDisposedException(nameof(ScanBuffer));

    /// <summary>Allocates an uninitialised buffer of <paramref name="length"/> bytes (1 to <see cref="MaxLength"/>).</summary>
    public static ScanBuffer Allocate(long length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, MaxLength);
        return new ScanBuffer(Marshal.AllocHGlobal((nint)length), length);
    }

    /// <summary>Copies <paramref name="count"/> bytes of <paramref name="source"/> from <paramref name="index"/> to <paramref name="offset"/>.</summary>
    public void Write(long offset, byte[] source, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(source);
        CheckRange(offset, count);
        Marshal.Copy(source, index, Address + (nint)offset, count);
    }

    /// <summary>Copies <paramref name="count"/> bytes at <paramref name="offset"/> into <paramref name="destination"/> from <paramref name="index"/>.</summary>
    public void Read(long offset, byte[] destination, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(destination);
        CheckRange(offset, count);
        Marshal.Copy(Address + (nint)offset, destination, index, count);
    }

    /// <summary>Sets every byte to zero (a block at a time; no managed array of the buffer's size).</summary>
    public void Clear()
    {
        byte[] zeros = new byte[(int)Math.Min(Length, 1 << 20)];
        for (long offset = 0; offset < Length; offset += zeros.Length)
        {
            Write(offset, zeros, 0, (int)Math.Min(zeros.Length, Length - offset));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        IntPtr pointer = Interlocked.Exchange(ref _pointer, IntPtr.Zero);
        if (pointer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private void CheckRange(long offset, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset + count, Length);
    }
}
