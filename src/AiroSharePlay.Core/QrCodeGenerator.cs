using System.Text;

namespace AiroSharePlay.Core;

/// <summary>
/// Self-contained ISO/IEC 18004 Byte-mode QR code matrix encoder (Versions 1..12, Error Correction L)
/// with zero third-party dependencies.
/// </summary>
public static class QrCodeGenerator
{
    // Total codewords & ECC codewords per block for Version 1..12 (ECC Level L, 1 or 2 blocks)
    static readonly (int DataBytes, int EccPerBlock, int BlocksGroup1, int DataGroup1, int BlocksGroup2, int DataGroup2)[] Versions =
    [
        (0, 0, 0, 0, 0, 0),
        (19, 7, 1, 19, 0, 0),
        (34, 10, 1, 34, 0, 0),
        (55, 15, 1, 55, 0, 0),
        (80, 20, 1, 80, 0, 0),
        (108, 26, 1, 108, 0, 0),
        (136, 18, 2, 68, 0, 0),
        (156, 20, 2, 78, 0, 0),
        (194, 24, 2, 97, 0, 0),
        (232, 30, 2, 116, 0, 0),
        (274, 18, 2, 68, 2, 69),
        (324, 20, 4, 81, 0, 0),
        (370, 24, 2, 92, 2, 93),
    ];

    static readonly int[][] AlignmentLocations =
    [
        [], [], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34],
        [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50], [6, 30, 54], [6, 32, 58],
    ];

    static readonly byte[] GfExp = new byte[512];
    static readonly byte[] GfLog = new byte[256];

    static QrCodeGenerator()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) GfExp[i] = GfExp[i - 255];
    }

    public static bool[,] Encode(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text ?? "");
        int ver = PickVersion(payload.Length);
        var spec = Versions[ver];
        int size = ver * 4 + 17;

        var rawData = BuildDataCodewords(payload, ver, spec.DataBytes);
        var codewords = AddErrorCorrectionAndInterleave(rawData, spec);

        var modules = new bool[size, size];
        var isFunction = new bool[size, size];
        DrawFunctionPatterns(modules, isFunction, ver, size);
        DrawCodewords(modules, isFunction, size, codewords);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var trial = (bool[,])modules.Clone();
            ApplyMask(trial, isFunction, size, mask);
            DrawFormatBits(trial, size, mask);
            int p = ComputePenalty(trial, size);
            if (p < bestPenalty)
            {
                bestPenalty = p;
                bestMask = mask;
            }
        }

        ApplyMask(modules, isFunction, size, bestMask);
        DrawFormatBits(modules, size, bestMask);
        return modules;
    }

    static int PickVersion(int byteCount)
    {
        for (int v = 1; v < Versions.Length; v++)
        {
            int headerBits = 4 + (v <= 9 ? 8 : 16);
            int capacityBits = Versions[v].DataBytes * 8;
            if (headerBits + byteCount * 8 <= capacityBits) return v;
        }
        throw new ArgumentException($"QR payload too long ({byteCount} bytes; max supported ~367 UTF-8 bytes).");
    }

    static byte[] BuildDataCodewords(byte[] payload, int version, int totalDataBytes)
    {
        var bits = new List<int>(totalDataBytes * 8);
        void AppendBits(int val, int len)
        {
            for (int i = len - 1; i >= 0; i--) bits.Add((val >> i) & 1);
        }

        AppendBits(0b0100, 4); // Byte mode
        AppendBits(payload.Length, version <= 9 ? 8 : 16);
        foreach (byte b in payload) AppendBits(b, 8);

        int capBits = totalDataBytes * 8;
        int term = Math.Min(4, capBits - bits.Count);
        AppendBits(0, term);
        while (bits.Count % 8 != 0) bits.Add(0);

        var bytes = new byte[totalDataBytes];
        int idx = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte v = 0;
            for (int j = 0; j < 8; j++) v = (byte)((v << 1) | bits[i + j]);
            bytes[idx++] = v;
        }
        byte[] pad = [0xEC, 0x11];
        for (int p = 0; idx < totalDataBytes; idx++, p ^= 1)
            bytes[idx] = pad[p];
        return bytes;
    }

    static byte[] AddErrorCorrectionAndInterleave(byte[] data, (int DataBytes, int EccPerBlock, int BlocksGroup1, int DataGroup1, int BlocksGroup2, int DataGroup2) spec)
    {
        var gen = BuildRsDivisor(spec.EccPerBlock);
        int totalBlocks = spec.BlocksGroup1 + spec.BlocksGroup2;
        var dataBlocks = new byte[totalBlocks][];
        var eccBlocks = new byte[totalBlocks][];

        int offset = 0;
        for (int b = 0; b < totalBlocks; b++)
        {
            int len = b < spec.BlocksGroup1 ? spec.DataGroup1 : spec.DataGroup2;
            var block = new byte[len];
            Array.Copy(data, offset, block, 0, len);
            offset += len;
            dataBlocks[b] = block;
            eccBlocks[b] = ComputeRsRemainder(block, gen, spec.EccPerBlock);
        }

        int maxDataLen = Math.Max(spec.DataGroup1, spec.DataGroup2);
        var result = new List<byte>(data.Length + totalBlocks * spec.EccPerBlock);
        for (int i = 0; i < maxDataLen; i++)
            for (int b = 0; b < totalBlocks; b++)
                if (i < dataBlocks[b].Length) result.Add(dataBlocks[b][i]);
        for (int i = 0; i < spec.EccPerBlock; i++)
            for (int b = 0; b < totalBlocks; b++)
                result.Add(eccBlocks[b][i]);
        return result.ToArray();
    }

    static byte[] BuildRsDivisor(int degree)
    {
        var poly = new byte[degree];
        poly[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                poly[j] = GfMultiply(poly[j], (byte)root);
                if (j + 1 < degree) poly[j] ^= poly[j + 1];
            }
            root = GfMultiply((byte)root, 0x02);
        }
        return poly;
    }

    static byte[] ComputeRsRemainder(byte[] data, byte[] divisor, int degree)
    {
        var rem = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, degree - 1);
            rem[degree - 1] = 0;
            for (int i = 0; i < degree; i++)
                rem[i] ^= GfMultiply(divisor[i], factor);
        }
        return rem;
    }

    static byte GfMultiply(byte a, byte b) =>
        (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    static void SetFunctionModule(bool[,] m, bool[,] fn, int x, int y, bool dark)
    {
        m[y, x] = dark;
        fn[y, x] = true;
    }

    static void DrawFinder(bool[,] m, bool[,] fn, int size, int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx, y = cy + dy;
                if (x < 0 || x >= size || y < 0 || y >= size) continue;
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunctionModule(m, fn, x, y, dist != 2 && dist != 4);
            }
        }
    }

    static void DrawAlignment(bool[,] m, bool[,] fn, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                SetFunctionModule(m, fn, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    static void DrawFunctionPatterns(bool[,] m, bool[,] fn, int ver, int size)
    {
        DrawFinder(m, fn, size, 3, 3);
        DrawFinder(m, fn, size, size - 4, 3);
        DrawFinder(m, fn, size, 3, size - 4);

        for (int i = 0; i < size; i++)
        {
            bool dark = i % 2 == 0;
            if (!fn[6, i]) SetFunctionModule(m, fn, i, 6, dark);
            if (!fn[i, 6]) SetFunctionModule(m, fn, 6, i, dark);
        }

        var locs = AlignmentLocations[ver];
        for (int i = 0; i < locs.Length; i++)
        {
            for (int j = 0; j < locs.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == locs.Length - 1) || (i == locs.Length - 1 && j == 0))
                    continue;
                DrawAlignment(m, fn, locs[i], locs[j]);
            }
        }

        DrawFormatBits(m, size, 0, fn);

        if (ver >= 7)
        {
            int rem = ver;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (ver << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + i % 3;
                int b = i / 3;
                SetFunctionModule(m, fn, a, b, bit);
                SetFunctionModule(m, fn, b, a, bit);
            }
        }
    }

    static void DrawFormatBits(bool[,] m, int size, int mask, bool[,]? fn = null)
    {
        // ECC L = 01
        int data = (1 << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        for (int i = 0; i <= 5; i++) SetMod(m, fn, 8, i, ((bits >> i) & 1) != 0);
        SetMod(m, fn, 8, 7, ((bits >> 6) & 1) != 0);
        SetMod(m, fn, 8, 8, ((bits >> 7) & 1) != 0);
        SetMod(m, fn, 7, 8, ((bits >> 8) & 1) != 0);
        for (int i = 9; i < 15; i++) SetMod(m, fn, 14 - i, 8, ((bits >> i) & 1) != 0);

        for (int i = 0; i < 8; i++) SetMod(m, fn, size - 1 - i, 8, ((bits >> i) & 1) != 0);
        for (int i = 8; i < 15; i++) SetMod(m, fn, 8, size - 15 + i, ((bits >> i) & 1) != 0);
        SetMod(m, fn, 8, size - 8, true);

        static void SetMod(bool[,] grid, bool[,]? func, int x, int y, bool dark)
        {
            grid[y, x] = dark;
            if (func is not null) func[y, x] = true;
        }
    }

    static void DrawCodewords(bool[,] m, bool[,] fn, int size, byte[] codewords)
    {
        int bitIdx = 0;
        int totalBits = codewords.Length * 8;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (!fn[y, x] && bitIdx < totalBits)
                    {
                        m[y, x] = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                }
            }
        }
    }

    static void ApplyMask(bool[,] m, bool[,] fn, int size, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (fn[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (invert) m[y, x] = !m[y, x];
            }
        }
    }

    static int ComputePenalty(bool[,] m, int size)
    {
        int penalty = 0;
        for (int y = 0; y < size; y++)
        {
            bool cur = false;
            int run = 0;
            for (int x = 0; x < size; x++)
            {
                if (m[y, x] == cur) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); cur = m[y, x]; run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int x = 0; x < size; x++)
        {
            bool cur = false;
            int run = 0;
            for (int y = 0; y < size; y++)
            {
                if (m[y, x] == cur) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); cur = m[y, x]; run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int y = 0; y < size - 1; y++)
            for (int x = 0; x < size - 1; x++)
            {
                bool c = m[y, x];
                if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1]) penalty += 3;
            }
        return penalty;
    }
}
