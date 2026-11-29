namespace Par2.Core;

/// <summary>
/// CCITT CRC-32 (polynomial 0xEDB88320, reversed) exactly as used by PAR
/// 2.0 for block checksums. The block CRC is computed with the running
/// value inverted before and after (crc = ~0 ^ CRCUpdateBlock(~0 ^ crc,...)).
/// </summary>
public static class Crc32
{
    internal static readonly uint[] Table = BuildTable(0xEDB88320);

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
        return crc;
    }

    /// <summary>Update the CRC with <paramref name="count"/> zero bytes.</summary>
    public static uint UpdateZeros(uint crc, int count)
    {
        // Process zero bytes quickly.
        while (count > 0)
        {
            int n = Math.Min(count, 8);
            for (int i = 0; i < n; i++)
                crc = (crc >> 8) ^ Table[crc & 0xFF];
            count -= n;
        }
        return crc;
    }

    /// <summary>
    /// Compute the PAR 2.0 CRC for a block: the block is treated as
    /// zero-padded to blocksize and the running CRC uses the ~0 ^ ... ^ ~0
    /// convention. Returns the final (un-inverted) CRC.
    /// </summary>
    public static uint BlockCrc(ReadOnlySpan<byte> data, int blockSize)
    {
        uint crc = 0;
        int len = data.Length;
        crc = ~Update(~crc, data);
        if (len < blockSize)
            crc = ~UpdateZeros(~crc, blockSize - len);
        return crc;
    }

    private static uint[] BuildTable(uint poly)
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c >> 1) ^ ((c & 1) != 0 ? poly : 0);
            table[i] = c;
        }
        return table;
    }
}

/// <summary>
/// Sliding CRC-32 over a fixed-size window, so every window position of a
/// large file can be checksummed in O(1) per byte. Used to locate source
/// blocks that sit at a different offset than their canonical position (a
/// mid-file deletion shifts every later block earlier in the file).
///
/// The sliding is exact because CRC-32's byte update is affine:
///     F(s, b) = (s &gt;&gt; 8) ^ Table[s ^ b] = T0(s) ^ Table[b],
/// where T0(s) = (s &gt;&gt; 8) ^ Table[s &amp; 0xFF] shifts a state one byte.
/// Dropping the first byte of an N-byte window and taking in one at the end:
///     state' = T0(state) ^ T^N(Table[drop]) ^ Table[in] ^ C,
///     C      = T^N(0xFFFFFFFF) ^ T^(N+1)(0xFFFFFFFF).
/// </summary>
public sealed class RollingCrc32
{
    private readonly uint[] _out = new uint[256]; // T^N(Table[b])
    private readonly uint _c;                     // T^N(0xFFFFFFFF) ^ T^(N+1)(0xFFFFFFFF)

    /// <summary>The internal (un-finalized) CRC state of the current window.</summary>
    public uint State { get; private set; }

    public RollingCrc32(int windowSize)
    {
        uint t;
        for (int b = 0; b < 256; b++)
        {
            t = Crc32.Table[b];
            for (int i = 0; i < windowSize; i++)
                t = (t >> 8) ^ Crc32.Table[t & 0xFF];
            _out[b] = t;
        }
        t = 0xFFFFFFFF;
        for (int i = 0; i < windowSize; i++)
            t = (t >> 8) ^ Crc32.Table[t & 0xFF];
        uint t0 = t;
        t = (t >> 8) ^ Crc32.Table[t & 0xFF];
        _c = t0 ^ t;
    }

    /// <summary>Start the scan at the first window of <paramref name="data"/>.</summary>
    public void Start(byte[] data, int windowSize)
    {
        State = Crc32.Update(0xFFFFFFFF, data.AsSpan(0, windowSize));
    }

    /// <summary>
    /// Slide the window one byte forward, dropping <paramref name="drop"/> and
    /// taking in <paramref name="incoming"/>.
    /// </summary>
    public void Slide(byte drop, byte incoming)
    {
        State = ((State >> 8) ^ Crc32.Table[State & 0xFF]) ^ _out[drop] ^ Crc32.Table[incoming] ^ _c;
    }

    /// <summary>The standard CRC-32 (final-xored) of the current window.</summary>
    public uint Crc => State ^ 0xFFFFFFFF;
}
