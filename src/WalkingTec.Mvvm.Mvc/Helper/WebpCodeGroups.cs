using System;
using SixLabors.ImageSharp;

namespace WalkingTec.Mvvm.Mvc.Imaging
{
    /// <summary>
    /// Reads the start of a lossless WebP bitstream, up to the image that assigns a group of prefix codes to each block of the picture, to know how many
    /// groups the picture has (WebP lossless bitstream specification, sections 4 to 6). The codes and the pixels that follow are not read.
    /// </summary>
    internal ref struct WebpCodeGroups
    {
        /// <summary>The most groups of a picture. The current encoders of libwebp and ImageSharp use at most 2600 blocks, so they have no more groups than that.</summary>
        internal const int MaxGroups = 4096;

        private const int Literals = 256;
        private const int Lengths = 24;
        private const int Distances = 40;
        private const int LongestCode = 15;

        // the order in which the lengths of the code length code are stored
        private static ReadOnlySpan<byte> LengthOrder => new byte[] { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };

        // the short distances: rows up in the upper half of a byte, 8 less the columns to the left in the lower half
        private static ReadOnlySpan<byte> NearDistances => new byte[]
        {
            0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1a, 0x26, 0x2a, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1b, 0x36, 0x3a,
            0x25, 0x2b, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1c, 0x35, 0x3b, 0x46, 0x4a, 0x24, 0x2c, 0x58, 0x45, 0x4b, 0x34, 0x3c, 0x03,
            0x57, 0x59, 0x13, 0x1d, 0x56, 0x5a, 0x23, 0x2d, 0x44, 0x4c, 0x55, 0x5b, 0x33, 0x3d, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1e,
            0x66, 0x6a, 0x22, 0x2e, 0x54, 0x5c, 0x43, 0x4d, 0x65, 0x6b, 0x32, 0x3e, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5d, 0x11, 0x1f,
            0x64, 0x6c, 0x42, 0x4e, 0x76, 0x7a, 0x21, 0x2f, 0x75, 0x7b, 0x31, 0x3f, 0x63, 0x6d, 0x52, 0x5e, 0x00, 0x74, 0x7c, 0x41,
            0x4f, 0x10, 0x20, 0x62, 0x6e, 0x30, 0x73, 0x7d, 0x51, 0x5f, 0x40, 0x72, 0x7e, 0x61, 0x6f, 0x50, 0x71, 0x7f, 0x60, 0x70
        };

        private readonly ReadOnlySpan<byte> data;
        // in bits
        private long position;

        private WebpCodeGroups(ReadOnlySpan<byte> data)
        {
            this.data = data;
            position = 0;
        }

        /// <summary>
        /// Refuses a picture with more groups than it has blocks, or than <see cref="MaxGroups"/>. <paramref name="data"/> starts after the header of the
        /// bitstream, with the transforms. The caller has checked <paramref name="size"/> against its limits.
        /// </summary>
        public static void Require(ReadOnlySpan<byte> data, Size size)
        {
            var groups = new WebpCodeGroups(data).Count(size.Width, size.Height, out var blocks);
            if (groups > Math.Min(blocks, MaxGroups))
            {
                throw Invalid();
            }
        }

        /// <summary>The number of groups, which is one more than the highest group that a block has.</summary>
        private int Count(int width, int height, out int blocks)
        {
            var transforms = 0;
            while (Read(1) == 1)
            {
                var transform = Read(2);
                if ((transforms & (1 << transform)) != 0)
                {
                    throw Invalid();
                }
                transforms |= 1 << transform;
                switch (transform)
                {
                    case 0:
                    case 1:
                        // predictor and colour: an image with one pixel for each block
                        ReadBlocks(width, height);
                        break;
                    case 3:
                        // palette: an image with one row; up to 16 colours are packed into fewer pixels
                        var colors = Read(8) + 1;
                        ReadImage(colors, 1);
                        width = Blocks(width, colors > 16 ? 0 : colors > 4 ? 1 : colors > 2 ? 2 : 3);
                        break;
                }
            }
            ReadCacheSize();
            blocks = 1;
            var rv = 1;
            if (Read(1) == 1)
            {
                var image = ReadBlocks(width, height);
                blocks = image.Length;
                foreach (var pixel in image)
                {
                    // red and green
                    rv = Math.Max(rv, (int)((pixel >> 8) & 0xFFFF) + 1);
                }
            }
            return rv;
        }

        private static int Blocks(int size, int bits) => (size + (1 << bits) - 1) >> bits;

        private uint[] ReadBlocks(int width, int height)
        {
            var bits = Read(3) + 2;
            return ReadImage(Blocks(width, bits), Blocks(height, bits));
        }

        private int ReadCacheSize()
        {
            if (Read(1) == 0)
            {
                return 0;
            }
            var bits = Read(4);
            if (bits < 1 || bits > 11)
            {
                throw Invalid();
            }
            return 1 << bits;
        }

        /// <summary>Reads an image that has one group of codes.</summary>
        private uint[] ReadImage(int width, int height)
        {
            var cache = new uint[ReadCacheSize()];
            var cached = 0;
            var green = ReadCode(Literals + Lengths + cache.Length);
            var red = ReadCode(Literals);
            var blue = ReadCode(Literals);
            var alpha = ReadCode(Literals);
            var distances = ReadCode(Distances);
            var rv = new uint[width * height];
            var at = 0;
            while (at < rv.Length)
            {
                var symbol = Next(green);
                if (symbol < Literals)
                {
                    rv[at++] = (uint)(symbol << 8 | Next(red) << 16 | Next(blue) | Next(alpha) << 24);
                }
                else if (symbol < Literals + Lengths)
                {
                    var length = ReadNumber(symbol - Literals);
                    var distance = Distance(ReadNumber(Next(distances)), width);
                    if (distance > at || length > rv.Length - at)
                    {
                        throw Invalid();
                    }
                    for (; length > 0; length--, at++)
                    {
                        rv[at] = rv[at - distance];
                    }
                }
                else
                {
                    // the cache holds the last pixel of each hash
                    var shift = 32 - System.Numerics.BitOperations.Log2((uint)cache.Length);
                    for (; cached < at; cached++)
                    {
                        cache[(rv[cached] * 0x1E35A7BDu) >> shift] = rv[cached];
                    }
                    rv[at++] = cache[symbol - Literals - Lengths];
                }
            }
            return rv;
        }

        // lengths and distances: a symbol, and extra bits from the fifth symbol on
        private int ReadNumber(int symbol)
        {
            if (symbol < 4)
            {
                return symbol + 1;
            }
            var extra = (symbol - 2) >> 1;
            return ((2 + (symbol & 1)) << extra) + Read(extra) + 1;
        }

        private static int Distance(int code, int width)
        {
            if (code > NearDistances.Length)
            {
                return code - NearDistances.Length;
            }
            var near = NearDistances[code - 1];
            return Math.Max(1, (near >> 4) * width + 8 - (near & 15));
        }

        /// <summary>Reads a prefix code of <paramref name="symbols"/> symbols and returns the table for <see cref="Next"/>.</summary>
        private int[] ReadCode(int symbols)
        {
            var lengths = new int[symbols];
            if (Read(1) == 1)
            {
                // one or two symbols
                var two = Read(1) == 1;
                SetLength(lengths, Read(Read(1) == 0 ? 1 : 8), 1, 1);
                if (two)
                {
                    SetLength(lengths, Read(8), 1, 1);
                }
                return MakeTable(lengths);
            }
            var stored = new int[LengthOrder.Length];
            var count = Read(4) + 4;
            for (var i = 0; i < count; i++)
            {
                stored[LengthOrder[i]] = Read(3);
            }
            var code = MakeTable(stored);
            var rest = Read(1) == 1 ? 2 + Read(2 + 2 * Read(3)) : symbols;
            var previous = 8;
            for (var symbol = 0; symbol < symbols && rest > 0; rest--)
            {
                var length = Next(code);
                switch (length)
                {
                    case 16:
                        symbol = SetLength(lengths, symbol, 3 + Read(2), previous);
                        break;
                    case 17:
                        symbol = SetLength(lengths, symbol, 3 + Read(3), 0);
                        break;
                    case 18:
                        symbol = SetLength(lengths, symbol, 11 + Read(7), 0);
                        break;
                    default:
                        symbol = SetLength(lengths, symbol, 1, length);
                        previous = length != 0 ? length : previous;
                        break;
                }
            }
            return MakeTable(lengths);
        }

        private static int SetLength(int[] lengths, int symbol, int count, int length)
        {
            if (count > lengths.Length - symbol)
            {
                throw Invalid();
            }
            lengths.AsSpan(symbol, count).Fill(length);
            return symbol + count;
        }

        /// <summary>
        /// A table that gives, for the next bits of the data, the symbol (from bit 4 on) and the length of its code (the lower 4 bits). A code with one symbol
        /// takes no bits. Every other code has to be complete.
        /// </summary>
        private static int[] MakeTable(int[] lengths)
        {
            var used = 0;
            var last = 0;
            var longest = 0;
            var space = 0;
            for (var symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] > 0)
                {
                    used++;
                    last = symbol;
                    longest = Math.Max(longest, lengths[symbol]);
                    space += 1 << (LongestCode - lengths[symbol]);
                }
            }
            if (used == 1)
            {
                return new[] { last << 4 };
            }
            if (space != 1 << LongestCode)
            {
                throw Invalid();
            }
            var rv = new int[1 << longest];
            var code = 0;
            for (var length = 1; length <= longest; length++, code <<= 1)
            {
                for (var symbol = 0; symbol < lengths.Length; symbol++)
                {
                    if (lengths[symbol] != length)
                    {
                        continue;
                    }
                    // the bits of a code are stored from its first bit on
                    var reversed = 0;
                    for (var bit = 0; bit < length; bit++)
                    {
                        reversed |= ((code >> bit) & 1) << (length - 1 - bit);
                    }
                    for (var i = reversed; i < rv.Length; i += 1 << length)
                    {
                        rv[i] = symbol << 4 | length;
                    }
                    code++;
                }
            }
            return rv;
        }

        private int Next(int[] table)
        {
            var entry = table[Peek() & (table.Length - 1)];
            Skip(entry & 15);
            return entry >> 4;
        }

        /// <summary>Reads up to 18 bits, of which the first is the lowest.</summary>
        private int Read(int count)
        {
            var rv = Peek() & ((1 << count) - 1);
            Skip(count);
            return rv;
        }

        // the next 25 bits or more; zeros follow the data
        private readonly int Peek()
        {
            var at = (int)(position >> 3);
            var rv = 0u;
            for (var i = 0; i < 4 && at + i < data.Length; i++)
            {
                rv |= (uint)data[at + i] << (8 * i);
            }
            return (int)(rv >> (int)(position & 7));
        }

        private void Skip(int count)
        {
            position += count;
            if (position > 8L * data.Length)
            {
                throw Invalid();
            }
        }

        private static InvalidImageContentException Invalid() => new InvalidImageContentException("Invalid WebP bitstream");
    }
}
