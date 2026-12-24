using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using SixLabors.ImageSharp;

namespace WalkingTec.Mvvm.Mvc.Imaging
{
    /// <summary>
    /// Rebuilds a JPEG picture for <see cref="ImageDecodeGuard"/> from the segments that its pixels, orientation, resolution and colours need. Everything
    /// else is left out. The segments are read the way ImageSharp reads them, up to the first end of image. The caller's bytes are not changed.
    /// </summary>
    internal static class JpegSegments
    {
        /// <summary>
        /// The most scans of a progressive picture. The standard scripts of libjpeg and mozjpeg use up to 6 for one component, 14 for three and 18 for four.
        /// </summary>
        internal const int MaxProgressiveScans = 32;

        /// <summary>
        /// How often the scans of a progressive picture may code each coefficient, on average: once and then one more bit at a time. The standard scripts of
        /// libjpeg and mozjpeg go up to 3, the scripts that mozjpeg searches for a picture up to 4.
        /// </summary>
        internal const int MaxProgressivePasses = 4;

        /// <summary>The largest colour profile that is kept; a picture with a larger one is decoded without it.</summary>
        internal const int MaxColorProfile = 4 * 1024 * 1024;

        // what a segment can hold besides its length
        private const int MaxPayload = ushort.MaxValue - 2;

        // the coefficients of a block
        private const int BlockSize = 64;

        private const byte HuffmanTables = 0xC4, ArithmeticTables = 0xCC, EndOfImage = 0xD9, StartOfScan = 0xDA, QuantizationTables = 0xDB,
            RestartInterval = 0xDD, App0 = 0xE0, App1 = 0xE1, App2 = 0xE2, App14 = 0xEE, App15 = 0xEF, Comment = 0xFE;

        /// <summary>
        /// A copy of the JPEG that holds its tables, frame header and, with <paramref name="withPixels"/>, its scans, the EXIF orientation and the colour
        /// profile. Without, it ends before the first scan. Required are: one frame header, before the first scan; tables that fill their
        /// segment; arithmetic coding only for a sequential picture without a restart interval; and scans that code each component of a sequential picture
        /// once, or stay within <see cref="MaxProgressiveScans"/> and <see cref="MaxProgressivePasses"/> for a progressive one.
        /// </summary>
        public static MemoryStream Of(ReadOnlySpan<byte> data, bool withPixels)
        {
            var rv = new MemoryStream(withPixels ? data.Length : 0);
            // start of image
            rv.Write(data.Slice(0, 2));
            using var profile = new MemoryStream();
            byte frame = 0;
            ScanBudget scans = null;
            var restarts = false;
            // whether something follows the last scan
            var closed = true;
            var hasResolution = false;
            var hasExif = false;
            var position = 2;
            while (NextMarker(data, ref position, out var marker))
            {
                if (marker == EndOfImage)
                {
                    break;
                }
                if (data.Length - position < 2)
                {
                    throw Invalid();
                }
                var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(position)) - 2;
                position += 2;
                if (length < 0 || length > data.Length - position)
                {
                    // the file ends within this segment: what precedes it is the picture
                    break;
                }
                var payload = data.Slice(position, length);
                if (IsFrameHeader(marker))
                {
                    if (frame != 0 || length < 6 || IsProgressiveArithmetic(marker))
                    {
                        throw Invalid();
                    }
                    frame = marker;
                    scans = new ScanBudget(frame, payload[5]);
                    WriteSegment(rv, marker, payload);
                }
                else if (marker == StartOfScan)
                {
                    if (!withPixels)
                    {
                        break;
                    }
                    if (frame == 0)
                    {
                        throw Invalid();
                    }
                    scans.Add(payload, restarts);
                    if (scans.Count == 1)
                    {
                        WriteColorProfile(rv, profile);
                    }
                    WriteSegment(rv, marker, payload);
                    position += length;
                    var end = EndOfScan(data, position);
                    rv.Write(data.Slice(position, end - position));
                    position = end;
                    closed = end < data.Length;
                    continue;
                }
                else if (marker == HuffmanTables || marker == ArithmeticTables)
                {
                    if (marker == HuffmanTables)
                    {
                        RequireHuffmanTables(payload);
                    }
                    else
                    {
                        RequireArithmeticTables(payload);
                    }
                    WriteSegment(rv, marker, payload);
                }
                else if (marker == QuantizationTables || marker == RestartInterval)
                {
                    restarts |= marker == RestartInterval && payload.IndexOfAnyExcept((byte)0) >= 0;
                    WriteSegment(rv, marker, payload);
                }
                else if (marker == App0 && !hasResolution && length >= 13 && payload.StartsWith("JFIF\0"u8))
                {
                    // without the thumbnail that may follow the resolution
                    WriteSegment(rv, marker, payload.Slice(0, 13));
                    hasResolution = true;
                }
                else if (marker == App1 && withPixels && !hasExif && payload.StartsWith("Exif\0\0"u8))
                {
                    WriteOrientation(rv, OrientationOf(payload.Slice(6)));
                    hasExif = true;
                }
                else if (marker == App2 && withPixels && (scans == null || scans.Count == 0) && length >= 14 && payload.StartsWith("ICC_PROFILE\0"u8))
                {
                    // the number and the count of the part follow the name
                    profile.Write(payload.Slice(14));
                }
                else if (marker == App14 && length >= 12 && payload.StartsWith("Adobe"u8))
                {
                    // the colour model of the components
                    WriteSegment(rv, marker, payload.Slice(0, 12));
                }
                else if (!(marker >= App0 && marker <= App15) && marker != Comment)
                {
                    // no known segment: reading goes on after the length, as in the decoder
                    continue;
                }
                position += length;
            }
            if (withPixels && (scans == null || scans.Count == 0))
            {
                throw Invalid();
            }
            if (withPixels && closed)
            {
                // a scan reads up to the next marker, also when the segment of that marker is left out
                WriteMarker(rv, EndOfImage);
            }
            rv.Position = 0;
            return rv;
        }

        // SOF0 to SOF15, without the three codes between them that are no frame headers. The decoder refuses those it does not know.
        private static bool IsFrameHeader(byte marker) => marker >= 0xC0 && marker <= 0xCF && marker != HuffmanTables && marker != 0xC8 && marker != ArithmeticTables;

        // SOF10 and SOF14
        private static bool IsProgressiveArithmetic(byte marker) => marker == 0xCA || marker == 0xCE;

        /// <summary>The scans that a picture may have.</summary>
        private sealed class ScanBudget
        {
            private readonly bool progressive;
            private readonly bool arithmetic;
            private readonly HashSet<byte> coded = new HashSet<byte>();
            private int coefficients;

            public ScanBudget(byte frame, int components)
            {
                progressive = frame == 0xC2;
                // SOF9 and later
                arithmetic = frame >= 0xC9;
                coefficients = components * BlockSize * MaxProgressivePasses;
            }

            public int Count { get; private set; }

            /// <summary>Takes a scan header into account, and refuses it when the picture may not have that scan.</summary>
            public void Add(ReadOnlySpan<byte> scan, bool restarts)
            {
                // the number of components; two bytes for each, the first is its name; the first and the last coefficient; the bits
                if ((restarts && arithmetic) || scan.Length < 6 || scan.Length != 4 + 2 * scan[0])
                {
                    throw Invalid();
                }
                Count++;
                if (progressive)
                {
                    coefficients -= scan[0] * CoefficientsOf(scan[scan.Length - 3], scan[scan.Length - 2]);
                    if (Count > MaxProgressiveScans || coefficients < 0)
                    {
                        throw Invalid();
                    }
                    return;
                }
                for (var i = 0; i < scan[0]; i++)
                {
                    if (!coded.Add(scan[1 + 2 * i]))
                    {
                        throw Invalid();
                    }
                }
            }
        }

        /// <summary>How many coefficients of a block a scan of a progressive picture codes.</summary>
        private static int CoefficientsOf(byte first, byte last)
        {
            if (last < first || last >= BlockSize)
            {
                throw Invalid();
            }
            return last - first + 1;
        }

        private static bool IsRestart(byte code) => code >= 0xD0 && code <= 0xD7;

        /// <summary>Reads up to and including the next marker that is neither a restart marker nor a stuffed byte.</summary>
        private static bool NextMarker(ReadOnlySpan<byte> data, ref int position, out byte marker)
        {
            position = EndOfScan(data, position);
            while (position < data.Length && data[position] == 0xFF)
            {
                position++;
            }
            marker = position < data.Length ? data[position] : (byte)0;
            return position++ < data.Length;
        }

        /// <summary>The position of the next marker that is neither a restart marker nor a stuffed byte, with its fill bytes; or the end of the data.</summary>
        private static int EndOfScan(ReadOnlySpan<byte> data, int position)
        {
            while (true)
            {
                var start = data.Slice(position).IndexOf((byte)0xFF);
                if (start < 0)
                {
                    return data.Length;
                }
                start += position;
                position = start + 1;
                while (position < data.Length && data[position] == 0xFF)
                {
                    position++;
                }
                if (position == data.Length)
                {
                    return data.Length;
                }
                if (data[position] != 0 && !IsRestart(data[position]))
                {
                    return start;
                }
                position++;
            }
        }

        private static void RequireHuffmanTables(ReadOnlySpan<byte> payload)
        {
            while (payload.Length > 0)
            {
                // class and number, then how many codes there are of each length
                const int header = 17;
                if (payload.Length < header)
                {
                    throw Invalid();
                }
                var codes = 0;
                foreach (var count in payload.Slice(1, header - 1))
                {
                    codes += count;
                }
                if (codes > 256 || payload.Length < header + codes)
                {
                    throw Invalid();
                }
                payload = payload.Slice(header + codes);
            }
        }

        private static void RequireArithmeticTables(ReadOnlySpan<byte> payload)
        {
            if (payload.Length % 2 != 0)
            {
                throw Invalid();
            }
            for (var i = 0; i < payload.Length; i += 2)
            {
                // class 0 or 1, number 0 to 3
                if ((payload[i] & 0xEC) != 0)
                {
                    throw Invalid();
                }
            }
        }

        /// <summary>The orientation in the first directory of the EXIF data; 0 when there is none.</summary>
        private static ushort OrientationOf(ReadOnlySpan<byte> exif)
        {
            const int entrySize = 12;
            if (exif.Length < 8)
            {
                return 0;
            }
            var littleEndian = exif[0] == 'I' && exif[1] == 'I';
            var directory = littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(exif.Slice(4)) : BinaryPrimitives.ReadUInt32BigEndian(exif.Slice(4));
            if (ReadUInt16(exif, 2, littleEndian) != 42 || directory > exif.Length - 2)
            {
                return 0;
            }
            var position = (int)directory;
            var entries = ReadUInt16(exif, position, littleEndian);
            position += 2;
            for (; entries > 0 && exif.Length - position >= entrySize; entries--, position += entrySize)
            {
                // tag, type (3: 16 bits, 4: 32 bits), count, value
                var type = ReadUInt16(exif, position + 2, littleEndian);
                if (ReadUInt16(exif, position, littleEndian) == 0x0112 && (type == 3 || type == 4))
                {
                    var value = ReadUInt16(exif, position + (type == 4 && !littleEndian ? 10 : 8), littleEndian);
                    return value <= 8 ? value : (ushort)0;
                }
            }
            return 0;
        }

        private static ushort ReadUInt16(ReadOnlySpan<byte> data, int at, bool littleEndian)
        {
            return littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at)) : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at));
        }

        /// <summary>Writes EXIF data that holds the orientation only.</summary>
        private static void WriteOrientation(MemoryStream rv, ushort orientation)
        {
            if (orientation == 0)
            {
                return;
            }
            WriteSegment(rv, App1, new byte[]
            {
                (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
                // big endian; the directory follows
                (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
                // one entry: tag, type, count, value
                0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0,
                // no other directory
                0, 0, 0, 0
            });
        }

        /// <summary>Writes the colour profile in as few segments as it fits in.</summary>
        private static void WriteColorProfile(MemoryStream rv, MemoryStream profile)
        {
            if (profile.Length > MaxColorProfile)
            {
                return;
            }
            const int partSize = MaxPayload - 14;
            var rest = profile.GetBuffer().AsSpan(0, (int)profile.Length);
            var count = (rest.Length + partSize - 1) / partSize;
            for (var number = 1; number <= count; number++)
            {
                var part = rest.Slice(0, Math.Min(partSize, rest.Length));
                WriteMarker(rv, App2);
                WriteLength(rv, 14 + part.Length);
                rv.Write("ICC_PROFILE\0"u8);
                rv.WriteByte((byte)number);
                rv.WriteByte((byte)count);
                rv.Write(part);
                rest = rest.Slice(part.Length);
            }
        }

        private static void WriteSegment(MemoryStream rv, byte marker, ReadOnlySpan<byte> payload)
        {
            WriteMarker(rv, marker);
            WriteLength(rv, payload.Length);
            rv.Write(payload);
        }

        private static void WriteMarker(MemoryStream rv, byte marker)
        {
            rv.WriteByte(0xFF);
            rv.WriteByte(marker);
        }

        // the length counts its own two bytes
        private static void WriteLength(MemoryStream rv, int payload)
        {
            rv.WriteByte((byte)((payload + 2) >> 8));
            rv.WriteByte((byte)(payload + 2));
        }

        private static InvalidImageContentException Invalid() => new InvalidImageContentException("Invalid JPEG layout");
    }
}
