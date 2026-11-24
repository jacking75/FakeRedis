namespace DummyRedis.Persistence;

/// <summary>
/// LZF compression (liblzf format, as used by Redis RDB files). The compressor is a simple greedy
/// implementation; its output is valid LZF that any lzf_decompress (including Redis') can read.
/// </summary>
public static class Lzf
{
    private const int MaxLiteral = 32;
    private const int MaxOffset = 8191;
    private const int MaxRef = 264; // (7 + 255) + 2

    /// <summary>Compresses <paramref name="input"/>. Returns null if the output would not be smaller than <paramref name="maxOutput"/>.</summary>
    public static byte[]? Compress(ReadOnlySpan<byte> input, int maxOutput)
    {
        if (input.Length == 0) return null;
        var output = new List<byte>(Math.Min(maxOutput, input.Length) + 16);
        var table = new Dictionary<int, int>();
        var literal = new List<byte>(MaxLiteral);

        void FlushLiterals()
        {
            if (literal.Count == 0) return;
            output.Add((byte)(literal.Count - 1));
            output.AddRange(literal);
            literal.Clear();
        }

        int ip = 0;
        while (ip < input.Length)
        {
            if (ip + 2 < input.Length)
            {
                int h = (input[ip] << 16) | (input[ip + 1] << 8) | input[ip + 2];
                bool found = table.TryGetValue(h, out var refPos);
                table[h] = ip;
                if (found)
                {
                    int off = ip - refPos - 1;
                    if (off <= MaxOffset)
                    {
                        int len = 3;
                        int maxLen = Math.Min(MaxRef, input.Length - ip);
                        while (len < maxLen && input[refPos + len] == input[ip + len]) len++;
                        FlushLiterals();
                        int lenField = len - 2;
                        if (lenField < 7)
                        {
                            output.Add((byte)((lenField << 5) | (off >> 8)));
                        }
                        else
                        {
                            output.Add((byte)((7 << 5) | (off >> 8)));
                            output.Add((byte)(lenField - 7));
                        }
                        output.Add((byte)(off & 0xff));
                        // index the positions inside the match (helps further matches)
                        for (int k = ip + 1; k < ip + len && k + 2 < input.Length; k++)
                            table[(input[k] << 16) | (input[k + 1] << 8) | input[k + 2]] = k;
                        ip += len;
                        if (output.Count >= maxOutput) return null;
                        continue;
                    }
                }
            }
            literal.Add(input[ip++]);
            if (literal.Count == MaxLiteral) FlushLiterals();
            if (output.Count + literal.Count + 1 >= maxOutput) return null;
        }
        FlushLiterals();
        return output.Count < maxOutput ? output.ToArray() : null;
    }

    /// <summary>Decompresses LZF data into exactly <paramref name="outLength"/> bytes. Throws on corrupt input.</summary>
    public static byte[] Decompress(ReadOnlySpan<byte> input, int outLength)
    {
        var output = new byte[outLength];
        int ip = 0, op = 0;
        while (ip < input.Length)
        {
            int ctrl = input[ip++];
            if (ctrl < 32)
            {
                int len = ctrl + 1;
                if (op + len > outLength || ip + len > input.Length) throw new InvalidDataException("Invalid LZF compressed string");
                input.Slice(ip, len).CopyTo(output.AsSpan(op));
                ip += len;
                op += len;
            }
            else
            {
                int len = ctrl >> 5;
                int refPos = op - ((ctrl & 0x1f) << 8) - 1;
                if (len == 7)
                {
                    if (ip >= input.Length) throw new InvalidDataException("Invalid LZF compressed string");
                    len += input[ip++];
                }
                if (ip >= input.Length) throw new InvalidDataException("Invalid LZF compressed string");
                refPos -= input[ip++];
                len += 2;
                if (refPos < 0 || op + len > outLength) throw new InvalidDataException("Invalid LZF compressed string");
                for (int i = 0; i < len; i++) output[op++] = output[refPos++];
            }
        }
        if (op != outLength) throw new InvalidDataException("Invalid LZF compressed string");
        return output;
    }
}
