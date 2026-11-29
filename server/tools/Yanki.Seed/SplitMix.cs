namespace Yanki.Seed;

/// <summary>
/// A small deterministic generator (SplitMix64). The seed plan must come out the same on every run with the same
/// parameters, so a resumed run writes exactly the rows the interrupted one would have written, on any .NET
/// version; <see cref="Random"/> makes no such promise across versions.
/// </summary>
internal struct SplitMix
{
    private ulong _state;

    public SplitMix(ulong seed) => _state = seed;

    /// <summary>A generator for one item, derived from the run seed and up to three coordinates.</summary>
    public static SplitMix For(ulong seed, long a, long b = 0, long c = 0)
    {
        ulong h = Mix(seed ^ 0x9E3779B97F4A7C15UL);
        h = Mix(h ^ (ulong)a);
        h = Mix(h ^ ((ulong)b * 0xBF58476D1CE4E5B9UL));
        h = Mix(h ^ ((ulong)c * 0x94D049BB133111EBUL));
        return new SplitMix(h);
    }

    public ulong NextUInt64()
    {
        _state += 0x9E3779B97F4A7C15UL;
        return Mix(_state);
    }

    /// <summary>Uniform in [0, 1).</summary>
    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    /// <summary>Uniform in (0, 1]: safe for logarithms and roots.</summary>
    public double NextOpenDouble() => ((NextUInt64() >> 11) + 1) * (1.0 / (1UL << 53));

    /// <summary>Uniform integer in [0, <paramref name="maxExclusive"/>).</summary>
    public int NextInt(int maxExclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExclusive);
        return (int)((NextUInt64() >> 33) * (ulong)maxExclusive >> 31);
    }

    /// <summary>Standard normal (Box-Muller).</summary>
    public double NextGaussian()
    {
        double u1 = NextOpenDouble();
        double u2 = NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    /// <summary>Bounded Pareto on [<paramref name="min"/>, <paramref name="max"/>] with shape <paramref name="alpha"/>.</summary>
    public double NextBoundedPareto(double min, double max, double alpha)
    {
        if (max <= min)
        {
            return min;
        }

        double u = NextDouble();
        double ratio = Math.Pow(min / max, alpha);
        return min / Math.Pow(1 - (u * (1 - ratio)), 1 / alpha);
    }

    /// <summary>Sixteen random bytes as a GUID (not a UUIDv7: client message ids of seeded history).</summary>
    public Guid NextGuid()
    {
        Span<byte> bytes = stackalloc byte[16];
        BitConverter.TryWriteBytes(bytes, NextUInt64());
        BitConverter.TryWriteBytes(bytes[8..], NextUInt64());
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
