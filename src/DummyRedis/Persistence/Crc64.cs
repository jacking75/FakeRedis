namespace DummyRedis.Persistence;

/// <summary>
/// CRC-64 as used by Redis (crc64.c): "Jones" polynomial 0xad93d23594c935a9, reflected input/output,
/// initial value 0, no final xor. Check value: crc64("123456789") == 0xe9c6d914c4b8d9ca.
/// </summary>
public static class Crc64
{
    private const ulong ReflectedPoly = 0x95AC9329AC4BC9B5UL; // bit-reversed 0xad93d23594c935a9
    private static readonly ulong[] Table = BuildTable();

    private static ulong[] BuildTable()
    {
        var t = new ulong[256];
        for (uint i = 0; i < 256; i++)
        {
            ulong crc = i;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ ReflectedPoly : crc >> 1;
            t[i] = crc;
        }
        return t;
    }

    public static ulong Compute(ReadOnlySpan<byte> data, ulong crc = 0)
    {
        foreach (var b in data) crc = Table[(byte)(crc ^ b)] ^ (crc >> 8);
        return crc;
    }
}
