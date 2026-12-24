using System;
using System.Buffers.Binary;
using System.IO;
using SixLabors.ImageSharp;

namespace WalkingTec.Mvvm.Mvc.Imaging
{
    /// <summary>
    /// Rebuilds a GIF picture for <see cref="ImageDecodeGuard"/> from the blocks that its frames need, and how often it repeats. Comments, text and other
    /// extensions are left out, and so are the frames that are not decoded. The caller's bytes are not changed.
    /// </summary>
    internal static class GifBlocks
    {
        private const byte ImageDescriptor = 0x2C, Extension = 0x21, Trailer = 0x3B, EndOfBlocks = 0;
        private const byte GraphicControl = 0xF9, Application = 0xFF;

        // signature, size of the screen, flags, background and aspect ratio
        private const int HeaderSize = 13;

        // position, size and flags of a frame
        private const int DescriptorSize = 9;

        // the length of the block, flags, delay, transparent colour and the end of the blocks
        private const int GraphicControlSize = 6;

        // the most codes that the image data can define
        private const int MaxCodes = 4096;

        /// <summary>
        /// A copy of the GIF that holds its header, global colour table, repeat count and first <see cref="ImageDecodeLimits.MaxFrames"/> frames, each with its
        /// graphic control and local colour table; without <paramref name="withPixels"/> no frame is written. A frame may lie outside the screen, but its own
        /// size has to be within <paramref name="limits"/> too. The image data of a frame ends with its last pixel. A frame with less data is the last one.
        /// </summary>
        public static MemoryStream Of(ReadOnlySpan<byte> data, ImageDecodeLimits limits, bool withPixels)
        {
            var position = HeaderSize;
            if (data.Length < HeaderSize || !TrySkip(data, ref position, ColorTableSize(data[10])))
            {
                throw Invalid();
            }
            var rv = new MemoryStream();
            rv.Write(data.Slice(0, position));
            var hasGlobalColors = ColorTableSize(data[10]) > 0;
            using var frames = new MemoryStream();
            var repeat = -1;
            ReadOnlySpan<byte> control = default;
            for (var left = Math.Max(1, limits.MaxFrames); left > 0 && position < data.Length;)
            {
                var introducer = data[position++];
                if (introducer == Trailer || introducer == EndOfBlocks)
                {
                    break;
                }
                if (introducer == ImageDescriptor)
                {
                    if (!CopyFrame(data, ref position, limits, control, hasGlobalColors, withPixels ? frames : null))
                    {
                        break;
                    }
                    control = default;
                    left--;
                }
                else if (introducer == Extension && position < data.Length)
                {
                    var label = data[position++];
                    if (label == GraphicControl)
                    {
                        var start = position;
                        if (!TrySkip(data, ref position, GraphicControlSize))
                        {
                            throw Invalid();
                        }
                        control = data.Slice(start, GraphicControlSize);
                        continue;
                    }
                    if (label == Application)
                    {
                        repeat = RepeatCountOf(data.Slice(position)) ?? repeat;
                    }
                    SkipBlocks(data, ref position);
                }
            }
            if (repeat >= 0)
            {
                rv.Write(new byte[] { Extension, Application, 11 });
                rv.Write("NETSCAPE2.0"u8);
                rv.Write(new byte[] { 3, 1, (byte)repeat, (byte)(repeat >> 8), EndOfBlocks });
            }
            frames.WriteTo(rv);
            rv.WriteByte(Trailer);
            rv.Position = 0;
            return rv;
        }

        /// <summary>Copies a frame, or only checks it when there is no <paramref name="rv"/>. False when no other frame can follow.</summary>
        private static bool CopyFrame(ReadOnlySpan<byte> data, ref int position, ImageDecodeLimits limits, ReadOnlySpan<byte> control, bool hasGlobalColors, MemoryStream rv)
        {
            var start = position;
            if (!TrySkip(data, ref position, DescriptorSize))
            {
                throw Invalid();
            }
            var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(start + 4));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(start + 6));
            var pixels = (long)width * height;
            if (pixels == 0 || width > limits.MaxWidth || height > limits.MaxHeight || pixels > limits.MaxPixels)
            {
                throw Invalid();
            }
            var colors = ColorTableSize(data[start + 8]);
            if (!TrySkip(data, ref position, colors) || position == data.Length)
            {
                return false;
            }
            var codeSize = data[position++];
            if (rv == null)
            {
                SkipBlocks(data, ref position);
                return true;
            }
            if (!control.IsEmpty)
            {
                rv.WriteByte(Extension);
                rv.WriteByte(GraphicControl);
                rv.Write(control.Slice(0, GraphicControlSize - 1));
                rv.WriteByte(EndOfBlocks);
            }
            rv.WriteByte(ImageDescriptor);
            rv.Write(data.Slice(start, DescriptorSize + colors));
            if (colors == 0 && !hasGlobalColors)
            {
                // the decoder reads no image data without colours
                rv.WriteByte(EndOfBlocks);
                return false;
            }
            rv.WriteByte(codeSize);
            var complete = true;
            if (codeSize >= 2 && codeSize <= 12)
            {
                start = position;
                complete = TryReadPixels(data, ref position, codeSize, pixels);
                while (!complete && NextBlock(data, ref position, out _))
                {
                    // the decoder reads the other rows from what is left
                }
                rv.Write(data.Slice(start, position - start));
            }
            rv.WriteByte(EndOfBlocks);
            SkipBlocks(data, ref position);
            return complete;
        }

        /// <summary>
        /// Reads the LZW codes up to the block that has the last of the <paramref name="pixels"/>; only the number of pixels of each code is needed. False when
        /// the data ends before, or has a code that is not defined; <paramref name="position"/> is then at the start of a block or at the end of the blocks.
        /// </summary>
        private static bool TryReadPixels(ReadOnlySpan<byte> data, ref int position, int codeSize, long pixels)
        {
            var clear = 1 << codeSize;
            if (clear >= MaxCodes)
            {
                return false;
            }
            var lengths = new ushort[MaxCodes];
            lengths.AsSpan(0, clear).Fill(1);
            var size = codeSize + 1;
            var available = clear + 2;
            var previous = -1;
            var buffer = 0;
            var bits = 0;
            while (NextBlock(data, ref position, out var block))
            {
                foreach (var value in block)
                {
                    buffer |= value << bits;
                    bits += 8;
                    while (bits >= size)
                    {
                        var code = buffer & ((1 << size) - 1);
                        buffer >>= size;
                        bits -= size;
                        if (code == clear)
                        {
                            size = codeSize + 1;
                            available = clear + 2;
                            previous = -1;
                            continue;
                        }
                        if (code == clear + 1 || code > (previous < 0 ? clear : available))
                        {
                            return false;
                        }
                        if (previous >= 0 && available < MaxCodes)
                        {
                            lengths[available++] = (ushort)(lengths[previous] + 1);
                            if (available == 1 << size && available < MaxCodes)
                            {
                                size++;
                            }
                        }
                        previous = code;
                        pixels -= lengths[code];
                        if (pixels <= 0)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        /// <summary>How often the animation repeats, when the application extension says so.</summary>
        private static int? RepeatCountOf(ReadOnlySpan<byte> extension)
        {
            // the length of the name, the name, the length of the data, its kind, the count
            if (extension.Length < 16 || extension[0] != 11 || extension[12] != 3
                || !(extension.Slice(1).StartsWith("NETSCAPE2.0"u8) || extension.Slice(1).StartsWith("ANIMEXTS1.0"u8)))
            {
                return null;
            }
            return BinaryPrimitives.ReadUInt16LittleEndian(extension.Slice(14));
        }

        // three bytes for each colour; 0 when the flags say that there is no table
        private static int ColorTableSize(byte flags) => (flags & 0x80) == 0 ? 0 : 3 * (2 << (flags & 7));

        private static bool TrySkip(ReadOnlySpan<byte> data, ref int position, int count)
        {
            if (count > data.Length - position)
            {
                return false;
            }
            position += count;
            return true;
        }

        /// <summary>Reads a block that has data. At the end of the blocks, or of the file, it stays where it is.</summary>
        private static bool NextBlock(ReadOnlySpan<byte> data, ref int position, out ReadOnlySpan<byte> block)
        {
            block = default;
            if (position >= data.Length || data[position] == EndOfBlocks || data[position] >= data.Length - position)
            {
                return false;
            }
            block = data.Slice(position + 1, data[position]);
            position += 1 + block.Length;
            return true;
        }

        /// <summary>Skips the blocks, with their end.</summary>
        private static void SkipBlocks(ReadOnlySpan<byte> data, ref int position)
        {
            while (NextBlock(data, ref position, out _))
            {
            }
            // a block that the file does not hold completely is the end of the file
            position = position < data.Length && data[position] == EndOfBlocks ? position + 1 : data.Length;
        }

        private static InvalidImageContentException Invalid() => new InvalidImageContentException("Invalid GIF layout");
    }
}
