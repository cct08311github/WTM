using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using SixLabors.ImageSharp;

namespace WalkingTec.Mvvm.Mvc.Imaging
{
    /// <summary>
    /// Rebuilds a PNG or WebP picture for <see cref="ImageDecodeGuard"/> from the chunks its pixels are made of (and, for PNG, gamma, cICP and
    /// resolution); everything else is left out. A picture that does not follow the rules given at <see cref="OfPng"/> and <see cref="OfWebp"/> is
    /// refused with an exception. The caller's bytes are not changed.
    /// </summary>
    internal static class PictureChunks
    {
        private static readonly string[] PngChunks = { "IHDR", "gAMA", "cICP", "pHYs", "PLTE", "tRNS", "IDAT" };
        private static readonly byte[] PngEnd = { 0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82 };

        /// <summary>
        /// A copy of the PNG that holds its header chunks and, with <paramref name="withPixels"/>, one IDAT chunk that is rebuilt from the rows of the
        /// picture. It is always a still picture: an animated PNG is reduced to its default image. The caller checks the size in the header against its
        /// limits before it asks for the pixels. Required are: one IHDR, which is the first chunk; chunk names of letters and lengths within the file;
        /// and image data in chunks with right checksums. Only the first run of IDAT chunks is used and nothing after it is read; the order and number of the
        /// other chunks are not checked.
        /// </summary>
        public static MemoryStream OfPng(ReadOnlySpan<byte> data, bool withPixels)
        {
            const int signature = 8;
            var rv = new MemoryStream();
            rv.Write(data.Slice(0, signature));
            using var imageData = new MemoryStream(withPixels ? data.Length : 0);
            var hasImageData = false;
            var rowBytes = 0L;
            var position = signature;
            // length + type + data + checksum
            while (data.Length - position >= 12)
            {
                var next = position + 12L + BinaryPrimitives.ReadUInt32BigEndian(data.Slice(position));
                var name = Encoding.ASCII.GetString(data.Slice(position + 4, 4));
                // the picture is the first run of image data
                if (hasImageData && name != "IDAT")
                {
                    break;
                }
                // the header is the first chunk and the only one of its kind
                if (next > data.Length || (name == "IHDR") != (position == signature) || !IsChunkName(name))
                {
                    throw InvalidPng();
                }
                var typeAndData = data.Slice(position + 4, (int)next - position - 8);
                if (name == "IHDR")
                {
                    rowBytes = PngRowBytes(typeAndData.Slice(4));
                }
                if (name == "IDAT")
                {
                    // the image data is written anew, so its checksum is verified here
                    if (Crc32(typeAndData) != BinaryPrimitives.ReadUInt32BigEndian(data.Slice((int)next - 4)))
                    {
                        throw InvalidPng();
                    }
                    hasImageData |= typeAndData.Length > 4;
                    if (withPixels)
                    {
                        imageData.Write(typeAndData.Slice(4));
                    }
                }
                else if (Array.IndexOf(PngChunks, name) >= 0)
                {
                    rv.Write(data.Slice(position, (int)next - position));
                }
                position = (int)next;
            }
            if (!hasImageData)
            {
                throw InvalidPng();
            }
            if (withPixels)
            {
                imageData.Position = 0;
                WritePngRows(rv, imageData, rowBytes);
            }
            rv.Write(PngEnd);
            rv.Position = 0;
            return rv;
        }

        /// <summary>The number of bytes in all rows of the picture, each with its filter byte, before compression.</summary>
        private static long PngRowBytes(ReadOnlySpan<byte> header)
        {
            if (header.Length != 13)
            {
                throw InvalidPng();
            }
            long width = BinaryPrimitives.ReadUInt32BigEndian(header);
            long height = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4));
            int depth = header[8];
            var bitsPerPixel = (header[9], depth) switch
            {
                (0, 1 or 2 or 4 or 8 or 16) => depth,
                (2, 8 or 16) => 3 * depth,
                (3, 1 or 2 or 4 or 8) => depth,
                (4, 8 or 16) => 2 * depth,
                (6, 8 or 16) => 4 * depth,
                _ => throw InvalidPng()
            };
            long Rows(long columns, long rows) => columns == 0 ? 0 : checked(rows * (1 + (columns * bitsPerPixel + 7) / 8));
            return header[12] switch
            {
                0 => Rows(width, height),
                // the seven passes of Adam7
                1 => checked(Rows((width + 7) / 8, (height + 7) / 8) + Rows((width + 3) / 8, (height + 7) / 8) + Rows((width + 3) / 4, (height + 3) / 8)
                    + Rows((width + 1) / 4, (height + 3) / 4) + Rows((width + 1) / 2, (height + 1) / 4) + Rows(width / 2, (height + 1) / 2)
                    + Rows(width, height / 2)),
                _ => throw InvalidPng()
            };
        }

        /// <summary>
        /// Writes one IDAT chunk with exactly <paramref name="rowBytes"/> bytes of rows from <paramref name="imageData"/>, compressed anew. Image data
        /// that is shorter, or that ends there with a wrong checksum, is refused; what follows the rows is left out.
        /// </summary>
        private static void WritePngRows(MemoryStream rv, Stream imageData, long rowBytes)
        {
            var start = (int)rv.Length;
            rv.Write(new byte[4]);
            rv.Write("IDAT"u8);
            // zlib header: deflate, 32 KB window
            rv.Write(new byte[] { 0x78, 0x01 });
            using (var source = new ZLibStream(imageData, CompressionMode.Decompress))
            using (var target = new DeflateStream(rv, CompressionLevel.Fastest, true))
            {
                var buffer = new byte[81920];
                while (rowBytes > 0)
                {
                    var read = source.Read(buffer, 0, (int)Math.Min(rowBytes, buffer.Length));
                    if (read == 0)
                    {
                        throw InvalidPng();
                    }
                    target.Write(buffer, 0, read);
                    rowBytes -= read;
                }
                // the checksum is verified on reading to the end
                source.ReadByte();
            }
            // the zlib checksum stays zero: the decoder does not use it
            rv.Write(new byte[4]);
            var chunk = rv.GetBuffer().AsSpan(start, (int)rv.Length - start);
            BinaryPrimitives.WriteInt32BigEndian(chunk, chunk.Length - 8);
            var checksum = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(checksum, Crc32(chunk.Slice(4)));
            rv.Write(checksum);
        }

        private static InvalidImageContentException InvalidPng() => new InvalidImageContentException("Invalid PNG layout");

        private static bool IsChunkName(string name)
        {
            foreach (var letter in name)
            {
                if (!char.IsAsciiLetter(letter))
                {
                    return false;
                }
            }
            return true;
        }

        private static readonly uint[] Crc32Table = MakeCrc32Table();

        private static uint[] MakeCrc32Table()
        {
            var rv = new uint[256];
            for (uint i = 0; i < rv.Length; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
                }
                rv[i] = value;
            }
            return rv;
        }

        // the checksum of a PNG chunk, over its type and data
        private static uint Crc32(ReadOnlySpan<byte> typeAndData)
        {
            var rv = uint.MaxValue;
            foreach (var b in typeAndData)
            {
                rv = Crc32Table[(byte)(rv ^ b)] ^ (rv >> 8);
            }
            return ~rv;
        }

        /// <summary>
        /// A copy of the WebP in one of three layouts: a bitstream; VP8X and one picture; or VP8X, ANIM and frames of one picture each. A picture is a
        /// bitstream (VP8 or VP8L) with at most one ALPH before it. A frame lies within the canvas, whose size is the one that is checked against the limits,
        /// and its bitstream has the size of the frame. The first <paramref name="decodedPictures"/> pictures also pass <see cref="WebpCodeGroups.Require"/>;
        /// the caller checks the size in the header against its limits before it asks for that.
        /// </summary>
        public static MemoryStream OfWebp(ReadOnlySpan<byte> data, int decodedPictures)
        {
            const int header = 12;
            var rv = new MemoryStream(data.Length);
            rv.Write(data.Slice(0, header));
            // what follows the RIFF chunk is left out
            data = data.Slice(0, (int)Math.Min(data.Length, 8L + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4))));
            var position = header;
            if (!NextWebpChunk(data, ref position, out var name, out var payload))
            {
                throw InvalidWebp();
            }
            if (name == "VP8X")
            {
                RequireSize(payload, 10);
                // the flags no longer announce a colour profile (0x20), EXIF (0x08) or XMP (0x04)
                var fields = payload.ToArray();
                fields[0] &= unchecked((byte)~0x2C);
                WriteWebpChunk(rv, name, fields);
                CopyWebpPicture(data, position, rv, false, new Size(ReadUInt24(payload, 4) + 1, ReadUInt24(payload, 7) + 1), decodedPictures);
            }
            else if (name == "VP8 " || name == "VP8L")
            {
                if (decodedPictures > 0)
                {
                    RequireCodeGroups(name, payload, default);
                }
                WriteWebpChunk(rv, name, payload);
            }
            else
            {
                throw InvalidWebp();
            }
            WriteSize(rv, 4);
            rv.Position = 0;
            return rv;
        }

        // Copies up to the first bitstream and ignores what follows it. The size is that of the frame, or of the canvas outside of a frame; there an ANIM
        // chunk before the bitstream makes it an animation.
        private static void CopyWebpPicture(ReadOnlySpan<byte> data, int position, MemoryStream rv, bool inFrame, Size size, int decodedPictures)
        {
            var alpha = false;
            scoped ReadOnlySpan<byte> alphaData = default;
            while (NextWebpChunk(data, ref position, out var name, out var payload))
            {
                switch (name)
                {
                    case "VP8 ":
                    case "VP8L":
                        if (inFrame && BitstreamSize(name, payload) != size)
                        {
                            throw InvalidWebp();
                        }
                        if (decodedPictures > 0)
                        {
                            RequireCodeGroups(name, payload, alphaData);
                        }
                        WriteWebpChunk(rv, name, payload);
                        return;
                    case "ALPH" when !alpha:
                        WriteWebpChunk(rv, name, payload);
                        alpha = true;
                        alphaData = payload;
                        break;
                    case "ANIM" when !inFrame && !alpha:
                        RequireSize(payload, 6);
                        WriteWebpChunk(rv, name, payload);
                        CopyWebpFrames(data, position, rv, size, decodedPictures);
                        return;
                    case "ALPH":
                    case "ANIM":
                    case "VP8X":
                        throw InvalidWebp();
                }
            }
            throw InvalidWebp();
        }

        private static void CopyWebpFrames(ReadOnlySpan<byte> data, int position, MemoryStream rv, Size canvas, int decodedPictures)
        {
            // position, size, duration and flags of a frame, which precede its own chunks
            const int frameHeader = 16;
            var frames = 0;
            while (NextWebpChunk(data, ref position, out var name, out var payload))
            {
                if (name == "VP8X" || name == "ANIM" || (name == "ANMF" && payload.Length < frameHeader))
                {
                    throw InvalidWebp();
                }
                if (name == "ANMF")
                {
                    // the position is stored in units of two pixels, the size less one
                    var frame = new Size(ReadUInt24(payload, 6) + 1, ReadUInt24(payload, 9) + 1);
                    if (2 * ReadUInt24(payload, 0) + frame.Width > canvas.Width || 2 * ReadUInt24(payload, 3) + frame.Height > canvas.Height)
                    {
                        throw InvalidWebp();
                    }
                    var size = (int)rv.Length + 4;
                    WriteWebpChunk(rv, name, payload.Slice(0, frameHeader));
                    CopyWebpPicture(payload.Slice(frameHeader), 0, rv, true, frame, decodedPictures - frames);
                    WriteSize(rv, size);
                    frames++;
                }
            }
            if (frames == 0)
            {
                throw InvalidWebp();
            }
        }

        // a VP8L bitstream, and the transparency of a VP8 bitstream when it is compressed the same way
        private static void RequireCodeGroups(string name, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> alpha)
        {
            var size = BitstreamSize(name, payload);
            if (name == "VP8L")
            {
                WebpCodeGroups.Require(payload.Slice(5), size);
            }
            else if (alpha.Length > 0 && (alpha[0] & 3) == 1)
            {
                WebpCodeGroups.Require(alpha.Slice(1), size);
            }
        }

        // the size in the header of a VP8 or VP8L bitstream
        private static Size BitstreamSize(string name, ReadOnlySpan<byte> payload)
        {
            if (payload.Length < (name == "VP8 " ? 10 : 5))
            {
                throw InvalidWebp();
            }
            if (name == "VP8 ")
            {
                // frame tag and start code, then 14 bits each and the scale
                return new Size(BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6)) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(8)) & 0x3FFF);
            }
            // signature, then 14 bits each, less one
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1));
            return new Size((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }

        private static bool NextWebpChunk(ReadOnlySpan<byte> data, ref int position, out string name, out ReadOnlySpan<byte> payload)
        {
            name = null;
            payload = default;
            if (data.Length - position < 8)
            {
                return false;
            }
            name = Encoding.ASCII.GetString(data.Slice(position, 4));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(position + 4));
            position += 8;
            if (size > data.Length - position)
            {
                throw InvalidWebp();
            }
            payload = data.Slice(position, (int)size);
            position += (int)size + (int)(size & 1);
            return true;
        }

        // the padding of an odd payload is counted in the size
        private static void WriteWebpChunk(MemoryStream rv, string name, ReadOnlySpan<byte> payload)
        {
            var size = (int)rv.Length + 4;
            rv.Write(Encoding.ASCII.GetBytes(name));
            rv.Write(new byte[4]);
            rv.Write(payload);
            if ((payload.Length & 1) != 0)
            {
                rv.WriteByte(0);
            }
            WriteSize(rv, size);
        }

        /// <summary>Sets the size field at <paramref name="at"/> to the number of bytes written after it.</summary>
        private static void WriteSize(MemoryStream rv, int at)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rv.GetBuffer().AsSpan(at), (uint)(rv.Length - at - 4));
        }

        private static int ReadUInt24(ReadOnlySpan<byte> data, int at) => data[at] | (data[at + 1] << 8) | (data[at + 2] << 16);

        private static void RequireSize(ReadOnlySpan<byte> payload, int size)
        {
            if (payload.Length != size)
            {
                throw InvalidWebp();
            }
        }

        private static InvalidImageContentException InvalidWebp() => new InvalidImageContentException("Invalid WebP layout");
    }
}
