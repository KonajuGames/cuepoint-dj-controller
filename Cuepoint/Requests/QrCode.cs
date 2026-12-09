using System.Text;

namespace Cuepoint.Requests;

/// <summary>
/// A QR code: a square of dark and light modules, which a phone's camera reads as text. Made for an address, as bytes
/// at error correction level M (about 15% of it can be lost), versions 1 to 10, up to 213 bytes: plenty for a web
/// address on the local network.
/// </summary>
/// <remarks>
/// Built as the QR code standard (ISO/IEC 18004) lays it out: the text as one segment of bytes, padded, split into
/// blocks each with its Reed–Solomon error correction, interleaved; drawn round the finder, timing and alignment
/// patterns; masked by whichever of the eight masks leaves the fewest patterns that confuse a reader.
/// </remarks>
sealed class QrCode
{
    /// <summary>
    /// The highest version made, 57 modules across.
    /// </summary>
    public const int MAX_VERSION = 10;

    // Level M's error correction codewords in each block, and how many blocks, by version.
    static readonly int[] EccPerBlock = [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    static readonly int[] Blocks = [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

    // Level M in the format bits.
    const int LEVEL_M = 0;

    readonly bool[,] _dark;
    readonly bool[,] _function;

    /// <summary>
    /// The version, 1 to <see cref="MAX_VERSION"/>.
    /// </summary>
    public int Version { get; }

    /// <summary>
    /// How many modules across, and down.
    /// </summary>
    public int Size { get; }

    /// <summary>
    /// The mask used, 0 to 7.
    /// </summary>
    public int Mask { get; }

    /// <summary>
    /// Whether the module <paramref name="x"/> across and <paramref name="y"/> down is dark.
    /// </summary>
    public bool this[int x, int y] => _dark[y, x];

    QrCode(int version, byte[] codewords, int? mask)
    {
        Version = version;
        Size = version * 4 + 17;
        _dark = new bool[Size, Size];
        _function = new bool[Size, Size];
        DrawFunctionPatterns();
        DrawCodewords(codewords);

        if (mask is null)
        {
            // The mask that scores best, each tried in turn.
            var best = int.MaxValue;
            for (var tried = 0; tried < 8; tried++)
            {
                ApplyMask(tried);
                DrawFormat(tried);
                var penalty = Penalty();
                if (penalty < best)
                    (best, mask) = (penalty, tried);
                ApplyMask(tried);
            }
        }
        Mask = mask!.Value;
        ApplyMask(Mask);
        DrawFormat(Mask);
    }

    /// <summary>
    /// The QR code for <paramref name="text"/>, at the smallest version it fits, with the best mask unless
    /// <paramref name="mask"/> is given. Throws <see cref="ArgumentException"/> if it's too long.
    /// </summary>
    public static QrCode For(string text, int? mask = null)
    {
        var data = Encoding.UTF8.GetBytes(text);
        for (var version = 1; version <= MAX_VERSION; version++)
        {
            var capacity = DataCodewords(version) * 8;
            var countBits = version <= 9 ? 8 : 16;
            if (4 + countBits + data.Length * 8 > capacity)
                continue;
            var bits = new BitWriter();
            // Byte mode, the count, the bytes.
            bits.Add(0b0100, 4);
            bits.Add(data.Length, countBits);
            foreach (var b in data)
                bits.Add(b, 8);
            // Up to four zeros to end it, to a whole byte, then the two padding bytes in turn to fill it.
            bits.Add(0, Math.Min(4, capacity - bits.Count));
            bits.Add(0, (8 - bits.Count % 8) % 8);
            for (var pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11)
                bits.Add(pad, 8);
            return new QrCode(version, WithErrorCorrection(version, bits.ToBytes()), mask);
        }
        throw new ArgumentException($"Too long for a QR code: {data.Length} bytes", nameof(text));
    }

    sealed class BitWriter
    {
        readonly List<bool> _bits = [];

        public int Count => _bits.Count;

        public void Add(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
                _bits.Add(((value >> i) & 1) != 0);
        }

        public byte[] ToBytes()
        {
            var bytes = new byte[_bits.Count / 8];
            for (var i = 0; i < _bits.Count; i++)
            {
                if (_bits[i])
                    bytes[i / 8] |= (byte)(0x80 >> (i % 8));
            }
            return bytes;
        }
    }

    /// <summary>
    /// How many modules carry codewords in <paramref name="version"/>: all but the function patterns and format and
    /// version bits.
    /// </summary>
    static int RawModules(int version)
    {
        var modules = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            var alignments = version / 7 + 2;
            modules -= (25 * alignments - 10) * alignments - 55;
            if (version >= 7)
                modules -= 36;
        }
        return modules;
    }

    internal static int DataCodewords(int version) => RawModules(version) / 8 - EccPerBlock[version] * Blocks[version];

    /// <summary>
    /// The data split into blocks, short ones first, each followed by its error correction, interleaved a codeword
    /// from each block at a time.
    /// </summary>
    static byte[] WithErrorCorrection(int version, byte[] data)
    {
        var blocks = Blocks[version];
        var eccLength = EccPerBlock[version];
        var raw = RawModules(version) / 8;
        var shortBlocks = blocks - raw % blocks;
        var shortLength = raw / blocks;
        var divisor = Divisor(eccLength);

        var split = new List<byte[]>();
        for (int i = 0, at = 0; i < blocks; i++)
        {
            var length = shortLength - eccLength + (i < shortBlocks ? 0 : 1);
            var part = data[at..(at + length)];
            at += length;
            var ecc = Remainder(part, divisor);
            // A short block gets a gap where the long ones have their last data codeword, so they line up.
            split.Add(i < shortBlocks ? [.. part, 0, .. ecc] : [.. part, .. ecc]);
        }

        var result = new List<byte>(raw);
        for (var i = 0; i < split[0].Length; i++)
        {
            for (var j = 0; j < split.Count; j++)
            {
                if (i != shortLength - eccLength || j >= shortBlocks)
                    result.Add(split[j][i]);
            }
        }
        return [.. result];
    }

    /// <summary>
    /// The Reed–Solomon generator polynomial of <paramref name="degree"/>, its leading 1 left out.
    /// </summary>
    internal static byte[] Divisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < degree)
                    result[j] ^= result[j + 1];
            }
            root = Multiply(root, 0x02);
        }
        return result;
    }

    /// <summary>
    /// The error correction codewords for <paramref name="data"/>.
    /// </summary>
    internal static byte[] Remainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++)
                result[i] ^= Multiply(divisor[i], factor);
        }
        return result;
    }

    /// <summary>
    /// Multiplies in GF(2⁸), modulo x⁸ + x⁴ + x³ + x² + 1.
    /// </summary>
    static byte Multiply(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    void Set(int x, int y, bool dark)
    {
        _dark[y, x] = dark;
        _function[y, x] = true;
    }

    void DrawFunctionPatterns()
    {
        for (var i = 0; i < Size; i++)
        {
            Set(6, i, i % 2 == 0);
            Set(i, 6, i % 2 == 0);
        }
        DrawFinder(3, 3);
        DrawFinder(Size - 4, 3);
        DrawFinder(3, Size - 4);

        var positions = AlignmentPositions();
        var last = positions.Length - 1;
        for (var i = 0; i < positions.Length; i++)
        {
            for (var j = 0; j < positions.Length; j++)
            {
                // Not over the finders, in three corners.
                if (!(i == 0 && j == 0 || i == 0 && j == last || i == last && j == 0))
                    DrawAlignment(positions[i], positions[j]);
            }
        }

        // Kept for the format bits, drawn once the mask's chosen, and the version's.
        DrawFormat(0);
        DrawVersion();
    }

    void DrawFinder(int x, int y)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                var (xx, yy) = (x + dx, y + dy);
                if (xx >= 0 && xx < Size && yy >= 0 && yy < Size)
                    Set(xx, yy, distance != 2 && distance != 4);
            }
        }
    }

    void DrawAlignment(int x, int y)
    {
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
                Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        }
    }

    int[] AlignmentPositions()
    {
        if (Version == 1)
            return [];
        var count = Version / 7 + 2;
        var step = (Version * 4 + count * 2 + 1) / (count * 2 - 2) * 2;
        var positions = new int[count];
        positions[0] = 6;
        for (int i = count - 1, at = Size - 7; i >= 1; i--, at -= step)
            positions[i] = at;
        return positions;
    }

    /// <summary>
    /// The format's fifteen bits: the level and the mask, with their error correction, masked as the standard says.
    /// </summary>
    internal static int FormatBits(int level, int mask)
    {
        var data = level << 3 | mask;
        var remainder = data;
        for (var i = 0; i < 10; i++)
            remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
        return (data << 10 | remainder) ^ 0x5412;
    }

    void DrawFormat(int mask)
    {
        var bits = FormatBits(LEVEL_M, mask);
        bool Bit(int i) => ((bits >> i) & 1) != 0;

        // Beside the top left finder.
        for (var i = 0; i <= 5; i++)
            Set(8, i, Bit(i));
        Set(8, 7, Bit(6));
        Set(8, 8, Bit(7));
        Set(7, 8, Bit(8));
        for (var i = 9; i < 15; i++)
            Set(14 - i, 8, Bit(i));

        // Again, split between the other two, with the dark module that's always there.
        for (var i = 0; i < 8; i++)
            Set(Size - 1 - i, 8, Bit(i));
        for (var i = 8; i < 15; i++)
            Set(8, Size - 15 + i, Bit(i));
        Set(8, Size - 8, true);
    }

    void DrawVersion()
    {
        if (Version < 7)
            return;
        var remainder = Version;
        for (var i = 0; i < 12; i++)
            remainder = (remainder << 1) ^ ((remainder >> 11) * 0x1F25);
        var bits = Version << 12 | remainder;
        for (var i = 0; i < 18; i++)
        {
            var dark = ((bits >> i) & 1) != 0;
            var (a, b) = (Size - 11 + i % 3, i / 3);
            Set(a, b, dark);
            Set(b, a, dark);
        }
    }

    /// <summary>
    /// The codewords' bits, up and down two columns at a time from the bottom right, round the function patterns,
    /// skipping the vertical timing pattern's column.
    /// </summary>
    void DrawCodewords(byte[] codewords)
    {
        var i = 0;
        for (var right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            for (var vertical = 0; vertical < Size; vertical++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? Size - 1 - vertical : vertical;
                    if (_function[y, x] || i >= codewords.Length * 8)
                        continue;
                    _dark[y, x] = ((codewords[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                    i++;
                }
            }
        }
    }

    void ApplyMask(int mask)
    {
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var flip = mask switch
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
                if (flip && !_function[y, x])
                    _dark[y, x] = !_dark[y, x];
            }
        }
    }

    /// <summary>
    /// How hard it'd be to read, by the standard's four rules: runs of five or more alike, two-by-two blocks alike,
    /// lookalikes of a finder's middle, and dark and light out of balance.
    /// </summary>
    int Penalty()
    {
        var penalty = 0;
        bool At(int x, int y, bool across) => across ? _dark[y, x] : _dark[x, y];

        foreach (var across in new[] { true, false })
        {
            for (var line = 0; line < Size; line++)
            {
                var run = 1;
                for (var i = 1; i < Size; i++)
                {
                    if (At(i, line, across) == At(i - 1, line, across))
                    {
                        run++;
                        if (run == 5)
                            penalty += 3;
                        else if (run > 5)
                            penalty++;
                    }
                    else
                        run = 1;
                }
                // Dark, light, three dark, light, dark, with four light on one side.
                for (var i = 0; i + 7 <= Size; i++)
                {
                    if (!(At(i, line, across) && !At(i + 1, line, across) && At(i + 2, line, across) && At(i + 3, line, across) && At(i + 4, line, across) && !At(i + 5, line, across) && At(i + 6, line, across)))
                        continue;
                    bool Light(int from, int to)
                    {
                        for (var k = from; k < to; k++)
                        {
                            if (k >= 0 && k < Size && At(k, line, across))
                                return false;
                        }
                        return true;
                    }
                    if (Light(i - 4, i) || Light(i + 7, i + 11))
                        penalty += 40;
                }
            }
        }

        for (var y = 0; y + 1 < Size; y++)
        {
            for (var x = 0; x + 1 < Size; x++)
            {
                var dark = _dark[y, x];
                if (dark == _dark[y, x + 1] && dark == _dark[y + 1, x] && dark == _dark[y + 1, x + 1])
                    penalty += 3;
            }
        }

        var darkCount = 0;
        foreach (var dark in _dark)
        {
            if (dark)
                darkCount++;
        }
        var total = Size * Size;
        var k5 = (Math.Abs(darkCount * 20 - total * 10) + total - 1) / total - 1;
        return penalty + Math.Max(0, k5) * 10;
    }
}
