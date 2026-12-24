using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Metadata.Profiles.Icc;
using SixLabors.ImageSharp.Metadata.Profiles.Xmp;
using SixLabors.ImageSharp.PixelFormats;
using WalkingTec.Mvvm.Mvc.Imaging;

namespace WalkingTec.Mvvm.Core.Test
{
    /// <summary>Which parts of a JPEG or GIF the picture guard of the framework hands to the decoder, and the layout it requires of JPEG, GIF and lossless WebP.</summary>
    [TestClass]
    public class ImageLayoutDecodeTest
    {
        private const byte App0 = 0xE0, App1 = 0xE1, App2 = 0xE2, App13 = 0xED, Frame = 0xC0, Huffman = 0xC4, EndOfImage = 0xD9, Scan = 0xDA, Comment = 0xFE;

        private static Image<Rgba32> Picture(int width, int height)
        {
            var rv = new Image<Rgba32>(width, height);
            var random = new Random(7);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    // a textured, a smooth and a plain part
                    rv[x, y] = x < width / 3 ? new Rgba32((byte)random.Next(60, 200), (byte)(y * 3), (byte)random.Next(20))
                        : x < width / 2 ? new Rgba32((byte)(x + y), (byte)(x * 2), (byte)(y * 2)) : new Rgba32(200, 30, 90);
                }
            }
            return rv;
        }

        private static byte[] Encoded(Image image, IImageEncoder encoder)
        {
            using var ms = new MemoryStream();
            image.Save(ms, encoder);
            return ms.ToArray();
        }

        private static byte[] Jpeg(JpegEncodingColor color = JpegEncodingColor.YCbCrRatio420, bool interleaved = true)
        {
            using var image = Picture(61, 47);
            return Encoded(image, new JpegEncoder { ColorType = color, Interleaved = interleaved, Quality = 90 });
        }

        private static byte[] ProgressiveJpeg() => Convert.FromBase64String(FrameworkImageEndpointsTest.ProgressiveJpegBase64);

        private static byte[] Join(IEnumerable<byte[]> parts) => parts.SelectMany(x => x).ToArray();

        private static byte[] Segment(byte marker, params byte[] payload)
        {
            return Join(new[] { new byte[] { 0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2) }, payload });
        }

        /// <summary>Start of image, then each segment (a scan with its data), then end of image.</summary>
        private static List<byte[]> Segments(byte[] jpeg)
        {
            var rv = new List<byte[]> { jpeg.AsSpan(0, 2).ToArray() };
            for (var position = 2; position < jpeg.Length;)
            {
                Assert.AreEqual(0xFF, jpeg[position], "a segment starts with its marker");
                var end = position + 2;
                if (jpeg[position + 1] != EndOfImage)
                {
                    end += (jpeg[position + 2] << 8) | jpeg[position + 3];
                }
                if (jpeg[position + 1] == Scan)
                {
                    while (end < jpeg.Length && (jpeg[end] != 0xFF || jpeg[end + 1] == 0 || (jpeg[end + 1] & 0xF8) == 0xD0))
                    {
                        end++;
                    }
                }
                rv.Add(jpeg.AsSpan(position, end - position).ToArray());
                position = end;
            }
            return rv;
        }

        private static byte[] Markers(byte[] jpeg) => Segments(jpeg).Select(s => s[1]).ToArray();

        /// <summary>The JPEG with <paramref name="added"/> after its start of image.</summary>
        private static byte[] With(byte[] jpeg, params byte[][] added)
        {
            var segments = Segments(jpeg);
            segments.InsertRange(1, added);
            return Join(segments);
        }

        /// <summary>The JPEG with the last <paramref name="scan"/> written <paramref name="times"/> more.</summary>
        private static byte[] WithScanAgain(byte[] jpeg, Func<byte[], bool> scan, int times)
        {
            var segments = Segments(jpeg);
            var one = segments.Last(s => s[1] == Scan && scan(s));
            segments.InsertRange(segments.Count - 1, Enumerable.Repeat(one, times));
            return Join(segments);
        }

        private static byte[] DecoderBytes(byte[] picture, bool withPixels, int frames = 1)
        {
            var method = typeof(ImageDecodeGuard).GetMethod("DecoderInput", BindingFlags.NonPublic | BindingFlags.Static);
            using var stream = new MemoryStream(picture);
            using var input = (MemoryStream)method.Invoke(null, new object[] { new ImageDecodeLimits { MaxFrames = frames }, stream, withPixels, null });
            return input.ToArray();
        }

        private static bool Validates(byte[] data) => ImageDecodeGuard.Validate(new MemoryStream(data), new ImageDecodeLimits(), out _);

        private static bool Decodes(byte[] data, int frames = 1)
        {
            var rv = ImageDecodeGuard.TryLoad(new MemoryStream(data), new ImageDecodeLimits { MaxFrames = frames }, out var image, out _);
            Assert.AreEqual(rv, image != null);
            image?.Dispose();
            return rv;
        }

        private static void AssertKeepsItsPixels(byte[] data, string what, int frames = 1)
        {
            using var expected = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = (uint)frames }, data);
            Assert.IsTrue(ImageDecodeGuard.TryLoad(new MemoryStream(data), new ImageDecodeLimits { MaxFrames = frames }, out var image, out var error), what + ": " + error);
            using (image)
            using (var actual = image.CloneAs<Rgba32>())
            {
                Assert.AreEqual(expected.Size, actual.Size, what);
                var a = new Rgba32[expected.Width * expected.Height];
                var b = new Rgba32[a.Length];
                Assert.AreEqual(expected.Frames.Count, actual.Frames.Count, what + ": frames");
                for (var i = 0; i < expected.Frames.Count; i++)
                {
                    expected.Frames[i].CopyPixelDataTo(a);
                    actual.Frames[i].CopyPixelDataTo(b);
                    Assert.IsTrue(a.AsSpan().SequenceEqual(b), what + ": frame " + i);
                }
            }
        }

        private static byte[] ColorProfile(int size)
        {
            var b = new byte[size];
            b[1] = (byte)(size >> 16);
            b[2] = (byte)(size >> 8);
            b[3] = (byte)size;
            b[8] = 4;
            Encoding.ASCII.GetBytes("mntrRGB XYZ ").CopyTo(b, 12);
            Encoding.ASCII.GetBytes("acsp").CopyTo(b, 36);
            for (var i = 132; i < size; i++) b[i] = (byte)(i * 31);
            return b;
        }

        [TestMethod]
        public void Jpeg_KeepsItsOrientationColourProfileAndResolution_AndNoOtherMetadata()
        {
            var profile = ColorProfile(150_000);
            byte[] data;
            using (var source = Picture(61, 47))
            {
                source.Metadata.HorizontalResolution = 72;
                source.Metadata.VerticalResolution = 72;
                source.Metadata.ExifProfile = new ExifProfile();
                source.Metadata.ExifProfile.SetValue(ExifTag.Make, "a camera");
                source.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)8);
                source.Metadata.IccProfile = new IccProfile(profile);
                source.Metadata.XmpProfile = new XmpProfile(Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>"));
                data = Encoded(source, new JpegEncoder());
            }

            Assert.IsTrue(ImageDecodeGuard.TryLoad(new MemoryStream(data), new ImageDecodeLimits(), out var image, out var error), error);
            using (image)
            {
                Assert.AreEqual(1, image.Metadata.ExifProfile.Values.Count, "EXIF values");
                Assert.IsTrue(image.Metadata.ExifProfile.TryGetValue(ExifTag.Orientation, out var orientation));
                Assert.AreEqual((ushort)8, orientation.Value);
                CollectionAssert.AreEqual(profile, image.Metadata.IccProfile.ToByteArray());
                Assert.AreEqual(72, image.Metadata.HorizontalResolution);
                Assert.IsNull(image.Metadata.XmpProfile);
            }
            var result = ImageDecodeGuard.Resize(new MemoryStream(data), 20, null, new ImageDecodeLimits());
            Assert.IsNotNull(result.Resized, result.Error);
            using (result.Resized)
            using (var thumbnail = Image.Load(result.Resized))
            {
                Assert.IsTrue(thumbnail.Metadata.ExifProfile.TryGetValue(ExifTag.Orientation, out var orientation));
                Assert.AreEqual((ushort)8, orientation.Value);
                CollectionAssert.AreEqual(profile, thumbnail.Metadata.IccProfile.ToByteArray());
                Assert.IsNull(thumbnail.Metadata.XmpProfile);
            }
        }

        [TestMethod]
        [DataRow(4 * 1024 * 1024, true)]
        [DataRow(4 * 1024 * 1024 + 1, false)]
        public void JpegColourProfile_IsKeptUpToItsLimit(int size, bool kept)
        {
            byte[] data;
            var profile = ColorProfile(size);
            using (var source = Picture(61, 47))
            {
                source.Metadata.IccProfile = new IccProfile(profile);
                data = Encoded(source, new JpegEncoder());
            }

            AssertKeepsItsPixels(data, "profile of " + size);
            Assert.IsTrue(ImageDecodeGuard.TryLoad(new MemoryStream(data), new ImageDecodeLimits(), out var image, out var error), error);
            using (image)
            {
                CollectionAssert.AreEqual(kept ? profile : null, image.Metadata.IccProfile?.ToByteArray());
            }
        }

        [TestMethod]
        [DataRow(true, 3)]
        [DataRow(false, 3)]
        [DataRow(true, 4)]
        [DataRow(false, 4)]
        public void JpegOrientation_IsReadInBothByteOrders(bool littleEndian, int type)
        {
            byte[] Number(int size, int value)
            {
                var b = new byte[size];
                for (var i = 0; i < size; i++) b[littleEndian ? i : size - 1 - i] = (byte)(value >> (8 * i));
                return b;
            }
            // a value of 16 (type 3) or 32 bits (type 4)
            byte[] Entry(int tag, int value) => Join(new[] { Number(2, tag), Number(2, type), Number(4, 1), type == 3 ? Join(new[] { Number(2, value), new byte[2] }) : Number(4, value) });
            for (var orientation = 1; orientation <= 8; orientation++)
            {
                var exif = Join(new[]
                {
                    Encoding.ASCII.GetBytes(littleEndian ? "Exif\0\0II" : "Exif\0\0MM"), Number(2, 42), Number(4, 10), new byte[2],
                    Number(2, 2), Entry(0x0103, 6), Entry(0x0112, orientation), new byte[4]
                });

                Assert.IsTrue(ImageDecodeGuard.TryLoad(new MemoryStream(With(Jpeg(), Segment(App1, exif))), new ImageDecodeLimits(), out var image, out var error), error);
                using (image)
                {
                    Assert.AreEqual(1, image.Metadata.ExifProfile.Values.Count, "EXIF values");
                    Assert.IsTrue(image.Metadata.ExifProfile.TryGetValue(ExifTag.Orientation, out var actual));
                    Assert.AreEqual((ushort)orientation, actual.Value);
                }
            }
        }

        [TestMethod]
        public void TheCopyOfAJpeg_HoldsOnlyWhatThePictureNeeds()
        {
            var profile = ColorProfile(3000);
            var name = Encoding.ASCII.GetBytes("ICC_PROFILE\0");
            var parts = Enumerable.Range(0, 3).Select(i => Segment(App2, Join(new[] { name, new[] { (byte)(i + 1), (byte)3 }, profile.AsSpan(i * 1000, 1000).ToArray() })));
            var plain = Jpeg();
            var added = parts.Append(Segment(App13, new byte[20])).Append(Segment(Comment, new byte[9])).Append(Segment(App1, Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0<x/>")));
            var sample = Join(new[] { With(plain, added.ToArray()), new byte[] { 1, 2, 3 }, plain });

            var copy = DecoderBytes(sample, true);

            var expected = Markers(plain).ToList();
            expected.Insert(expected.IndexOf(Scan), App2);
            CollectionAssert.AreEqual(expected, Markers(copy), "one segment for the profile, nothing after the end of the image");
            CollectionAssert.AreEqual(profile, Segments(copy).Single(s => s[1] == App2).AsSpan(4 + 14).ToArray());
            CollectionAssert.AreEqual(Markers(plain).TakeWhile(m => m != Scan).ToArray(), Markers(DecoderBytes(sample, false)), "the header ends before the first scan");
        }

        [TestMethod]
        public void Jpeg_KeepsItsPixels()
        {
            foreach (var color in new[] { JpegEncodingColor.YCbCrRatio420, JpegEncodingColor.YCbCrRatio444, JpegEncodingColor.YCbCrRatio411, JpegEncodingColor.Luminance, JpegEncodingColor.Rgb, JpegEncodingColor.Cmyk, JpegEncodingColor.Ycck })
            {
                AssertKeepsItsPixels(Jpeg(color), color.ToString());
                AssertKeepsItsPixels(Jpeg(color, false), color + ", one scan for each component");
            }
            var progressive = ProgressiveJpeg();
            AssertKeepsItsPixels(progressive, "progressive");
            AssertKeepsItsPixels(Join(new[] { progressive, new byte[] { 0, 0, 0 } }), "progressive, with other data after it");
            AssertKeepsItsPixels(Join(Segments(progressive).Select((s, i) => i == 0 ? s : Join(new[] { new byte[] { 0xFF, 0xFF }, s }))), "progressive, with fill bytes");
            AssertKeepsItsPixels(progressive.AsSpan(0, progressive.Length - 2).ToArray(), "progressive, without end of image");
            var sequential = Jpeg();
            var cut = new byte[] { 0xFF, App1, 0x40, 0, 1, 2, 3 };
            AssertKeepsItsPixels(Join(new[] { sequential.AsSpan(0, sequential.Length - 2).ToArray(), cut }), "ends within a segment after the scan");
            AssertKeepsItsPixels(Join(new[] { sequential.AsSpan(0, sequential.Length - 2).ToArray(), Segment(Comment, 1, 2, 3) }), "ends with a comment after the scan");
        }

        [TestMethod]
        public void SequentialJpeg_CodesEachComponentOnce()
        {
            var separate = Jpeg(JpegEncodingColor.YCbCrRatio444, false);
            Assert.AreEqual(3, Markers(separate).Count(m => m == Scan), "the sample has one scan for each component");
            Assert.IsTrue(Decodes(separate));

            Assert.IsFalse(Decodes(WithScanAgain(separate, _ => true, 1)));
            Assert.IsFalse(Decodes(WithScanAgain(Jpeg(), _ => true, 1)), "all components in one scan");

            // the third scan names the second component
            var segments = Segments(separate);
            var last = segments.Last(s => s[1] == Scan);
            last[5] = segments.Where(s => s[1] == Scan).ElementAt(1)[5];
            Assert.IsFalse(Decodes(Join(segments)), "one component twice");
        }

        [TestMethod]
        public void ProgressiveJpeg_StaysWithinTheScansOfTheStandardScripts()
        {
            var data = ProgressiveJpeg();
            Assert.AreEqual(10, Markers(data).Count(m => m == Scan), "the script of libjpeg for three components");
            // the first coefficient of all components, or the others of one component
            Func<byte[], bool> small = s => s[4] == 3, large = s => s[4] == 1;

            Assert.IsTrue(Decodes(WithScanAgain(data, small, 22)), "32 scans");
            Assert.IsFalse(Decodes(WithScanAgain(data, small, 23)), "33 scans");
            // the script codes 447 coefficients of the 3 * 64 of a block, the last scan 63
            Assert.IsTrue(Decodes(WithScanAgain(data, large, 5)), "at most four times each coefficient, on average");
            Assert.IsFalse(Decodes(WithScanAgain(data, large, 6)), "more than four times each coefficient, on average");
        }

        // cjpeg -arithmetic, 24x16 gray; ImageSharp cannot write one
        private const string ArithmeticJpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/yQALCAAQABgBAREA/8wABgAQEAX/2gAIAQEAAD8A/wC7sFLxwIcrzpqJcplml59w3AjaFNBT5+1q/9k=";

        // the same picture with cjpeg -restart 1
        private const string ArithmeticJpegWithRestartsBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/yQALCAAQABgBAREA/8wABgAQEAX/3QAEAAP/2gAIAQEAAD8A/wC7sFLxwIcrzpqJcplml6D/0P8AkadRxwIcussoPmuVoDsO/9k=";

        // the same picture with cjpeg -progressive
        private const string ProgressiveArithmeticJpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/ygALCAAQABgBAREA/8wABAAQ/9oACAEBAAAAAf8Ad0PfstRZwv/MAAQQBf/aAAgBAQABBQITkUeSphDUaoD/zAAEEAX/2gAIAQEABj8CwP/MAAQQBf/aAAgBAQABPyGoY1WA/9oACAEBAAAAEFD/zAAEEAX/2gAIAQEAAT8Q00Bd0P/Z";

        [TestMethod]
        public void ArithmeticJpeg_IsDecodedWhenSequentialAndWithoutRestartInterval()
        {
            var data = Convert.FromBase64String(ArithmeticJpegBase64);
            CollectionAssert.Contains(Markers(data), (byte)0xC9, "the sample uses arithmetic coding");
            AssertKeepsItsPixels(data, "arithmetic coding");
            AssertKeepsItsPixels(With(data, Segment(0xDD, 0, 0)), "arithmetic coding, restart interval 0");

            Assert.IsFalse(Decodes(Convert.FromBase64String(ArithmeticJpegWithRestartsBase64)), "arithmetic coding, with a restart interval");
            Assert.IsTrue(Decodes(With(Jpeg(), Segment(0xDD, 0, 0xFF))), "Huffman coding with a restart interval");
            Assert.IsFalse(Decodes(Convert.FromBase64String(ProgressiveArithmeticJpegBase64)), "arithmetic coding, progressive");
        }

        [TestMethod]
        public void JpegWithAnotherLayout_IsRefused()
        {
            var data = Jpeg();
            var segments = Segments(data);
            byte[] Replace(byte marker, Func<byte[], byte[]> change) => Join(segments.Select(s => s[1] == marker ? change(s) : s));
            var samples = new Dictionary<string, byte[]>
            {
                ["a second frame header"] = Replace(Frame, s => Join(new[] { s, s })),
                ["Huffman tables that do not fill their segment"] = Replace(Huffman, s => Segment(Huffman, Join(new[] { s.AsSpan(4).ToArray(), new byte[1] }))),
                ["arithmetic tables of an odd length"] = With(data, Segment(0xCC, 0, 16, 0))
            };
            foreach (var (what, sample) in samples)
            {
                Assert.IsFalse(Validates(sample), what + ": Validate");
                Assert.IsFalse(Decodes(sample), what + ": TryLoad");
            }
            Assert.IsFalse(Decodes(Join(segments.Where(s => s[1] != Scan))), "no scan");
        }

        // the disposal method of a frame
        private const byte Keep = 1, Background = 2, Previous = 3;

        private static byte[] Number16(int value) => new[] { (byte)value, (byte)(value >> 8) };

        private static byte[] GifHeader(int width, int height)
        {
            // a global table of four colours
            return Join(new[] { Encoding.ASCII.GetBytes("GIF89a"), Number16(width), Number16(height), new byte[] { 0x81, 1, 0, 0, 0, 0, 250, 40, 30, 20, 200, 90, 10, 60, 220 } });
        }

        /// <summary>A frame whose image data holds <paramref name="pixels"/> pixels, each with a code of its own.</summary>
        private static byte[] GifFrame(int left, int top, int width, int height, int pixels, byte disposal = Keep, bool localColors = false)
        {
            var bits = new BitWriter();
            for (var i = 0; i < pixels; i++)
            {
                if (i % 2 == 0) bits.Write(4, 3);
                bits.Write((i + i / width) % 4, 3);
            }
            var codes = bits.Write(5, 3).ToArray();
            var blocks = Enumerable.Range(0, (codes.Length + 254) / 255).Select(i => codes.AsSpan(i * 255, Math.Min(255, codes.Length - i * 255)).ToArray());
            return Join(new[]
            {
                new byte[] { 0x21, 0xF9, 4, (byte)(disposal << 2), 10, 0, 0, 0, 0x2C }, Number16(left), Number16(top), Number16(width), Number16(height),
                localColors ? new byte[] { 0x81, 9, 9, 9, 100, 0, 0, 0, 100, 0, 0, 0, 100, 2 } : new byte[] { 0, 2 },
                Join(blocks.Select(b => b.Prepend((byte)b.Length).ToArray())), new byte[1]
            });
        }

        private static readonly byte[] GifEnd = { 0x3B };

        [TestMethod]
        public void TheCopyOfAGif_HoldsOnlyItsFramesAndRepeatCount()
        {
            var header = GifHeader(8, 6);
            var repeat = Join(new[] { new byte[] { 0x21, 0xFF, 11 }, Encoding.ASCII.GetBytes("NETSCAPE2.0"), new byte[] { 3, 1, 5, 0, 0 } });
            var comment = new byte[] { 0x21, 0xFE, 2, 65, 66, 1, 67, 0 };
            var text = Join(new[] { new byte[] { 0x21, 0x01, 12 }, new byte[12], new byte[] { 1, 65, 0 } });
            var other = Join(new[] { new byte[] { 0x21, 0xFF, 11 }, Encoding.ASCII.GetBytes("ICCRGBG1012"), new byte[] { 2, 1, 2, 0 } });
            var frames = Enumerable.Range(0, 3).Select(i => GifFrame(i, i, 4, 3, 12, localColors: i == 1)).ToArray();
            var sample = Join(new[] { header, comment, repeat, other, frames[0], text, frames[1], comment, frames[2], GifEnd, comment });

            CollectionAssert.AreEqual(Join(new[] { header, repeat, frames[0], GifEnd }), DecoderBytes(sample, true), "MaxFrames 1");
            CollectionAssert.AreEqual(Join(new[] { header, repeat, frames[0], frames[1], frames[2], GifEnd }), DecoderBytes(sample, true, 10), "MaxFrames 10");
            CollectionAssert.AreEqual(Join(new[] { header, repeat, GifEnd }), DecoderBytes(sample, false), "header only");
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(10)]
        public void Gif_KeepsItsPixels(int frames)
        {
            foreach (var disposal in new[] { Keep, Background, Previous })
            {
                var parts = Enumerable.Range(0, 3).Select(i => GifFrame(i, 2 - i, 5, 4, 20, i == 0 ? Keep : disposal, i == 1)).ToArray();
                AssertKeepsItsPixels(Join(new[] { GifHeader(8, 6), Join(parts), GifEnd }), "disposal " + disposal, frames);
                AssertKeepsItsPixels(Join(new[] { GifHeader(8, 6), Join(parts) }), "no trailer, disposal " + disposal, frames);
            }
            AssertKeepsItsPixels(Join(new[] { GifHeader(8, 6), GifFrame(5, 3, 7, 9, 63), GifFrame(20, 20, 2, 2, 4), GifEnd }), "frames beyond the screen", frames);
            AssertKeepsItsPixels(Join(new[] { GifHeader(8, 6), GifFrame(0, 0, 8, 6, 20), GifEnd }), "less image data than pixels", frames);
            AssertKeepsItsPixels(Join(new[] { GifHeader(8, 6), GifFrame(0, 0, 8, 6, 60), GifFrame(0, 0, 8, 6, 48), GifEnd }), "more image data than pixels", frames);
            using var image = Picture(130, 90);
            using var second = Picture(130, 90);
            image.Frames.AddFrame(second.Frames.RootFrame);
            AssertKeepsItsPixels(Encoded(image, new GifEncoder()), "encoded by ImageSharp", frames);
        }

        [TestMethod]
        public void GifFrame_StaysWithinTheLimits()
        {
            var limits = new ImageDecodeLimits { MaxWidth = 20, MaxHeight = 30, MaxPixels = 500 };
            bool Passes(int width, int height, bool decode)
            {
                var data = Join(new[] { GifHeader(8, 6), GifFrame(0, 0, width, height, width * height), GifEnd });
                if (!decode)
                {
                    return ImageDecodeGuard.Validate(new MemoryStream(data), limits, out _);
                }
                var rv = ImageDecodeGuard.TryLoad(new MemoryStream(data), limits, out var image, out _);
                image?.Dispose();
                return rv;
            }
            foreach (var decode in new[] { false, true })
            {
                Assert.IsTrue(Passes(20, 25, decode), "20x25");
                Assert.IsTrue(Passes(16, 30, decode), "16x30");
                Assert.IsFalse(Passes(21, 1, decode), "width");
                Assert.IsFalse(Passes(1, 31, decode), "height");
                Assert.IsFalse(Passes(20, 26, decode), "pixels");
            }
        }

        [TestMethod]
        public void Gif_HasAtMostMaxFramesFrames()
        {
            foreach (var disposal in new[] { Keep, Background, Previous })
            {
                var data = Join(new[] { GifHeader(8, 6), Join(Enumerable.Repeat(GifFrame(0, 0, 8, 6, 48, disposal), 5)), GifEnd });
                foreach (var frames in new[] { 1, 3, 10 })
                {
                    Assert.IsTrue(ImageDecodeGuard.TryLoad(new MemoryStream(data), new ImageDecodeLimits { MaxFrames = frames }, out var image, out var error), error);
                    using (image) Assert.AreEqual(Math.Min(frames, 5), image.Frames.Count, $"disposal {disposal}, MaxFrames {frames}");
                }
            }
        }

        [TestMethod]
        public void GifFrameWithLessImageData_IsTheLastOne()
        {
            var data = Join(new[] { GifHeader(8, 6), GifFrame(0, 0, 8, 6, 48), GifFrame(0, 0, 8, 6, 20), GifFrame(0, 0, 8, 6, 48), GifEnd });

            Assert.IsTrue(ImageDecodeGuard.TryLoad(new MemoryStream(data), new ImageDecodeLimits { MaxFrames = 10 }, out var image, out var error), error);
            using (image) Assert.AreEqual(2, image.Frames.Count);
        }

        private sealed class BitWriter
        {
            private readonly List<byte> bytes = new List<byte>();
            private int used;

            public BitWriter Write(int value, int count)
            {
                for (var i = 0; i < count; i++, used++)
                {
                    if (used % 8 == 0) bytes.Add(0);
                    bytes[used / 8] |= (byte)(((value >> i) & 1) << (used % 8));
                }
                return this;
            }

            // a prefix code of one symbol
            public BitWriter Symbol(int value) => Write(1, 1).Write(0, 1).Write(1, 1).Write(value, 8);

            public byte[] ToArray() => bytes.ToArray();
        }

        /// <summary>A lossless picture of one colour, in blocks of 4x4 pixels that all use the last of <paramref name="groups"/> groups of codes.</summary>
        private static byte[] CodeGroups(int groups, bool header, int width, int height)
        {
            var bits = new BitWriter();
            if (header)
            {
                bits.Write(0x2F, 8).Write(width - 1, 14).Write(height - 1, 14).Write(0, 4);
            }
            // no transform, no colour cache, groups for blocks of 4x4 pixels; their image has no cache
            bits.Write(0, 1).Write(0, 1).Write(1, 1).Write(0, 3).Write(0, 1);
            bits.Symbol((groups - 1) & 0xFF).Symbol((groups - 1) >> 8).Symbol(0).Symbol(0).Symbol(0);
            for (var i = 0; i < groups; i++)
            {
                bits.Symbol(90).Symbol(200).Symbol(30).Symbol(255).Symbol(0);
            }
            return bits.ToArray();
        }

        private static byte[] Chunk(string name, params byte[][] payload)
        {
            var data = Join(payload);
            return Join(new[] { Encoding.ASCII.GetBytes(name), BitConverter.GetBytes(data.Length), data, new byte[data.Length & 1] });
        }

        private static byte[] WebpFile(params byte[][] chunks) => Chunk("RIFF", chunks.Prepend(Encoding.ASCII.GetBytes("WEBP")).ToArray());

        private static byte[] Size24(int width, int height) => Join(new[] { BitConverter.GetBytes(width - 1).AsSpan(0, 3).ToArray(), BitConverter.GetBytes(height - 1).AsSpan(0, 3).ToArray() });

        [TestMethod]
        public void LosslessWebp_HasNoMoreCodeGroupsThanBlocks()
        {
            byte[] Still(int groups) => WebpFile(Chunk("VP8L", CodeGroups(groups, true, 8, 8)));
            byte[] FrameOf(int groups) => Chunk("ANMF", new byte[6], Size24(8, 8), new byte[4], Chunk("VP8L", CodeGroups(groups, true, 8, 8)));
            byte[] Animated(params int[] groups) => WebpFile(groups.Select(FrameOf).Prepend(Chunk("ANIM", new byte[6])).Prepend(Chunk("VP8X", new byte[] { 2, 0, 0, 0 }, Size24(8, 8))).ToArray());
            byte[] lossy;
            using (var image = new Image<Rgba32>(8, 8, new Rgba32(200, 90, 30)))
            {
                lossy = Encoded(image, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy });
            }
            var bitstream = lossy.AsSpan(20, BitConverter.ToInt32(lossy, 16)).ToArray();
            byte[] Transparent(int groups) => WebpFile(Chunk("VP8X", new byte[] { 16, 0, 0, 0 }, Size24(8, 8)), Chunk("ALPH", new byte[] { 1 }, CodeGroups(groups, false, 8, 8)), Chunk("VP8 ", bitstream));

            // 8x8 pixels are four blocks
            foreach (var groups in new[] { 1, 4 })
            {
                AssertKeepsItsPixels(Still(groups), groups + " groups");
                AssertKeepsItsPixels(Animated(groups), groups + " groups, animated");
                AssertKeepsItsPixels(Transparent(groups), groups + " groups, transparency");
            }
            Assert.IsFalse(Decodes(Still(5)));
            Assert.IsFalse(Decodes(Animated(5)));
            Assert.IsFalse(Decodes(Transparent(5)));
            Assert.IsTrue(Decodes(Animated(4, 5)), "the second frame is not decoded");
            Assert.IsFalse(Decodes(Animated(4, 5), 2), "the second frame is decoded");
        }

        [TestMethod]
        public void LosslessWebp_HasAtMost4096CodeGroups()
        {
            // 65x64 blocks
            Assert.IsFalse(Decodes(WebpFile(Chunk("VP8L", CodeGroups(4097, true, 260, 256)))));
        }

        [TestMethod]
        public void LosslessWebp_KeepsItsPixels()
        {
            using var image = Picture(400, 260);
            foreach (var method in new[] { WebpEncodingMethod.Fastest, WebpEncodingMethod.Default, WebpEncodingMethod.BestQuality })
            {
                AssertKeepsItsPixels(Encoded(image, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless, Method = method }), method.ToString());
            }
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++) image[x, y] = new Rgba32((byte)(image[x, y].R & 0x80), (byte)(image[x, y].G & 0xC0), 0);
            }
            AssertKeepsItsPixels(Encoded(image, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }), "few colours");
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++) image[x, y] = new Rgba32(image[x, y].R, image[x, y].G, image[x, y].B, (byte)(x * y));
            }
            AssertKeepsItsPixels(Encoded(image, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy }), "lossy with transparency");
        }
    }
}
