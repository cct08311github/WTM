using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Png.Chunks;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Metadata.Profiles.Icc;
using SixLabors.ImageSharp.Metadata.Profiles.Xmp;
using SixLabors.ImageSharp.PixelFormats;
using WalkingTec.Mvvm.Mvc.Imaging;

namespace WalkingTec.Mvvm.Core.Test
{
    /// <summary>What the picture guard of the framework decodes: which formats, and which of them keep their metadata.</summary>
    [TestClass]
    public class ImageMetadataDecodeTest
    {
        private static IImageEncoder Encoder(string format) => format switch
        {
            "png" => new PngEncoder(),
            "webp" => new WebpEncoder(),
            "jpg" => new JpegEncoder(),
            "gif" => new GifEncoder(),
            _ => new BmpEncoder()
        };

        /// <summary>A 40x20 picture with an EXIF orientation, XMP, an ICC profile and (PNG) a text entry, as far as the format can hold them.</summary>
        private static byte[] WithMetadata(string format)
        {
            using var img = new Image<Rgba32>(40, 20, new Rgba32(10, 120, 200, 255));
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            img.Metadata.ExifProfile = exif;
            img.Metadata.XmpProfile = new XmpProfile(Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>"));
            img.Metadata.IccProfile = new IccProfile(MinimalIccProfile());
            img.Metadata.GetPngMetadata().TextData.Add(new PngTextData("Comment", "a note", string.Empty, string.Empty));
            using var ms = new MemoryStream();
            img.Save(ms, Encoder(format));
            return ms.ToArray();
        }

        // header of an RGB display profile with an empty tag table
        private static byte[] MinimalIccProfile()
        {
            var b = new byte[132];
            b[3] = 132;
            b[8] = 4;
            Encoding.ASCII.GetBytes("mntr").CopyTo(b, 12);
            Encoding.ASCII.GetBytes("RGB ").CopyTo(b, 16);
            Encoding.ASCII.GetBytes("XYZ ").CopyTo(b, 20);
            new byte[] { 0x07, 0xEA, 0, 1, 0, 1 }.CopyTo(b, 24);
            Encoding.ASCII.GetBytes("acsp").CopyTo(b, 36);
            new byte[] { 0, 0, 0xF6, 0xD6, 0, 1, 0, 0, 0, 0, 0xD3, 0x2D }.CopyTo(b, 68);
            return b;
        }

        private static void AssertNoMetadata(Image image, string what)
        {
            Assert.IsNull(image.Metadata.ExifProfile, what + ": EXIF");
            Assert.IsNull(image.Metadata.XmpProfile, what + ": XMP");
            Assert.IsNull(image.Metadata.IccProfile, what + ": ICC");
        }

        [TestMethod]
        [DataRow("png")]
        [DataRow("webp")]
        public void PngAndWebp_AreDecodedWithoutTheirMetadata(string format)
        {
            var data = WithMetadata(format);
            using (var control = Image.Load(data))
            {
                Assert.IsNotNull(control.Metadata.ExifProfile, "the sample has EXIF");
                Assert.IsNotNull(control.Metadata.XmpProfile, "the sample has XMP");
                Assert.IsNotNull(control.Metadata.IccProfile, "the sample has an ICC profile");
                if (format == "png") Assert.AreNotEqual(0, control.Metadata.GetPngMetadata().TextData.Count, "the sample has text");
            }

            using var source = new MemoryStream(data);
            Assert.IsTrue(ImageDecodeGuard.TryLoad(source, new ImageDecodeLimits(), out var image, out var error), error);
            using (image)
            {
                Assert.AreEqual(40, image.Width);
                AssertNoMetadata(image, format);
                Assert.AreEqual(0, image.Metadata.GetPngMetadata().TextData.Count, "text");
            }

            using var again = new MemoryStream(data);
            var result = ImageDecodeGuard.Resize(again, 10, null, new ImageDecodeLimits());
            Assert.IsNotNull(result.Resized, result.Error);
            using (result.Resized)
            using (var thumbnail = Image.Load(result.Resized))
            {
                AssertNoMetadata(thumbnail, format + " thumbnail");
            }
        }

        [TestMethod]
        public void JpegThumbnail_KeepsTheExifOrientation()
        {
            using var source = new MemoryStream(WithMetadata("jpg"));
            var result = ImageDecodeGuard.Resize(source, 10, null, new ImageDecodeLimits());

            Assert.IsNotNull(result.Resized, result.Error);
            using (result.Resized)
            using (var thumbnail = Image.Load(result.Resized))
            {
                Assert.IsNotNull(thumbnail.Metadata.ExifProfile);
                Assert.IsTrue(thumbnail.Metadata.ExifProfile.TryGetValue(ExifTag.Orientation, out var orientation));
                Assert.AreEqual((ushort)6, orientation.Value);
            }
        }

        // the options are not visible through Validate, which only answers yes or no
        [TestMethod]
        [DataRow("png", true)]
        [DataRow("webp", true)]
        [DataRow("jpg", false)]
        [DataRow("gif", false)]
        public void TheFormatAtTheCurrentPosition_DecidesWhetherMetadataIsRead(string format, bool skipped)
        {
            var picture = WithMetadata(format);
            var data = new byte[picture.Length + 5];
            picture.CopyTo(data, 5);
            using var stream = new MemoryStream(data) { Position = 5 };
            var method = typeof(ImageDecodeGuard).GetMethod("DecoderInput", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);

            var arguments = new object[] { new ImageDecodeLimits(), stream, true, null };
            var input = (Stream)method.Invoke(null, arguments);

            Assert.AreEqual(skipped, ((DecoderOptions)arguments[3]).SkipMetadata);
            Assert.AreNotSame(stream, input, "every format is read from a copy");
            Assert.AreEqual(5, stream.Position, "the stream is left where it was");
        }

        private static byte[] DecoderBytes(byte[] picture, bool withPixels = true)
        {
            var method = typeof(ImageDecodeGuard).GetMethod("DecoderInput", BindingFlags.NonPublic | BindingFlags.Static);
            using var stream = new MemoryStream(picture);
            using var input = (MemoryStream)method.Invoke(null, new object[] { new ImageDecodeLimits(), stream, withPixels, null });
            return input.ToArray();
        }

        private static bool Holds(byte[] data, string chunk) => data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(chunk)) >= 0;

        /// <summary>Animated pictures with frames that differ, so that the encoder writes bitstreams of different lengths.</summary>
        private static byte[] Animated(IImageEncoder encoder, int size)
        {
            using var img = new Image<Rgba32>(size, size, new Rgba32(10, 120, 200, 255));
            for (var i = 1; i < 3; i++)
            {
                using var next = new Image<Rgba32>(size, size, new Rgba32((byte)(60 * i), 40, 90, 255));
                for (var x = 0; x < size; x += i + 1) next[x, x] = new Rgba32(255, 255, (byte)x, 255);
                img.Frames.AddFrame(next.Frames.RootFrame);
            }
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            img.Metadata.ExifProfile = exif;
            img.Metadata.XmpProfile = new XmpProfile(Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>"));
            img.Metadata.IccProfile = new IccProfile(MinimalIccProfile());
            using var ms = new MemoryStream();
            img.Save(ms, encoder);
            return ms.ToArray();
        }

        [TestMethod]
        [DataRow("png", new[] { "iCCP", "eXIf", "tEXt", "iTXt", "zTXt" })]
        [DataRow("webp", new[] { "ICCP", "EXIF", "XMP " })]
        public void TheDecoderIsGivenNoMetadataChunks(string format, string[] chunks)
        {
            var data = WithMetadata(format);
            Assert.IsTrue(chunks.Any(c => Holds(data, c)), "the sample has metadata chunks");

            var input = DecoderBytes(data);

            foreach (var chunk in chunks) Assert.IsFalse(Holds(input, chunk), chunk);
        }

        [TestMethod]
        [DataRow(false, 40)]
        [DataRow(false, 33)]
        [DataRow(true, 40)]
        [DataRow(true, 33)]
        public void AnimatedWebp_KeepsItsFramesAndNoMetadata(bool lossy, int size)
        {
            var data = Animated(new WebpEncoder { FileFormat = lossy ? WebpFileFormatType.Lossy : WebpFileFormatType.Lossless }, size);
            Assert.IsTrue(Holds(data, "ANMF") && Holds(data, "EXIF"), "the sample is animated and has metadata");

            var input = DecoderBytes(data);
            foreach (var chunk in new[] { "ICCP", "EXIF", "XMP " }) Assert.IsFalse(Holds(input, chunk), chunk);

            foreach (var frames in new[] { 1, 10 })
            {
                var limits = new ImageDecodeLimits { MaxFrames = frames };
                using var source = new MemoryStream(data);
                Assert.IsTrue(ImageDecodeGuard.TryLoad(source, limits, out var image, out var error), error);
                using (image)
                {
                    Assert.AreEqual(size, image.Width);
                    Assert.AreEqual(Math.Min(frames, 3), image.Frames.Count);
                    AssertNoMetadata(image, "animated webp");
                }
            }
        }

        // chunks in the order in which they are stored, the chunks of a frame in brackets
        private static string WebpLayout(byte[] data, int position = 12)
        {
            var names = new System.Collections.Generic.List<string>();
            while (position + 8 <= data.Length)
            {
                var name = Encoding.ASCII.GetString(data, position, 4).Trim();
                var size = BitConverter.ToInt32(data, position + 4);
                var payload = data.AsSpan(position + 8, size).ToArray();
                names.Add(name == "ANMF" ? "ANMF[" + WebpLayout(payload, 16) + "]" : name + (name is "VP8X" or "ANIM" ? size.ToString() : ""));
                position += 8 + size + (size & 1);
            }
            return string.Join(" ", names);
        }

        private static byte[] Join(params byte[][] parts) => parts.SelectMany(x => x).ToArray();

        private static byte[] WebpChunk(string name, params byte[][] payload)
        {
            var data = Join(payload);
            return Join(Encoding.ASCII.GetBytes(name), BitConverter.GetBytes(data.Length), data, new byte[data.Length & 1]);
        }

        private static byte[] WebpFile(params byte[][] chunks)
        {
            var body = Join(chunks);
            return Join(Encoding.ASCII.GetBytes("RIFF"), BitConverter.GetBytes(body.Length + 4), Encoding.ASCII.GetBytes("WEBP"), body);
        }

        // whole chunks of a WebP, in order
        private static byte[][] WebpChunks(byte[] data)
        {
            var rv = new System.Collections.Generic.List<byte[]>();
            for (var position = 12; position + 8 <= data.Length;)
            {
                var size = BitConverter.ToInt32(data, position + 4);
                rv.Add(data.AsSpan(position, Math.Min(8 + size + (size & 1), data.Length - position)).ToArray());
                position += 8 + size + (size & 1);
            }
            return rv.ToArray();
        }

        private static byte[] ChunkNamed(byte[][] chunks, string name) => chunks.First(c => Encoding.ASCII.GetString(c, 0, 4) == name);

        private static byte[] Encoded(IImageEncoder encoder, int width, int height, int frames, byte alpha)
        {
            Image<Rgba32> Frame(int n)
            {
                var img = new Image<Rgba32>(width, height);
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        img[x, y] = new Rgba32((byte)(x * 7 + n * 40), (byte)(y * 11), (byte)(x * y + n), (x + y + n) % 3 == 0 ? alpha : (byte)255);
                    }
                }
                return img;
            }
            using var all = Frame(0);
            for (var n = 1; n < frames; n++)
            {
                using var next = Frame(n);
                all.Frames.AddFrame(next.Frames.RootFrame);
            }
            using var ms = new MemoryStream();
            all.Save(ms, encoder);
            return ms.ToArray();
        }

        private static void AssertSamePixels(Image<Rgba32> expected, Image actual, string what)
        {
            Assert.AreEqual(expected.Frames.Count, actual.Frames.Count, what + ": frames");
            Assert.AreEqual(expected.Size, actual.Size, what + ": size");
            using var pixels = actual.CloneAs<Rgba32>();
            var a = new Rgba32[expected.Width * expected.Height];
            var b = new Rgba32[a.Length];
            for (var f = 0; f < expected.Frames.Count; f++)
            {
                expected.Frames[f].CopyPixelDataTo(a);
                pixels.Frames[f].CopyPixelDataTo(b);
                Assert.IsTrue(a.AsSpan().SequenceEqual(b), what + ": pixels of frame " + f);
            }
        }

        private static void AssertRefused(byte[] data, string what)
        {
            foreach (var frames in new[] { 1, 10 })
            {
                var limits = new ImageDecodeLimits { MaxFrames = frames };
                using var stream = new MemoryStream(data);
                Assert.IsFalse(ImageDecodeGuard.Validate(stream, limits, out _), what + ": Validate, MaxFrames " + frames);
                stream.Position = 0;
                Assert.IsFalse(ImageDecodeGuard.TryLoad(stream, limits, out var image, out _), what + ": TryLoad, MaxFrames " + frames);
                Assert.IsNull(image);
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(3)]
        public void Webp_KeepsItsPixels_AlsoWithUnknownChunks(int frames)
        {
            foreach (var format in new[] { WebpFileFormatType.Lossy, WebpFileFormatType.Lossless })
            foreach (var alpha in new byte[] { 255, 90 })
            foreach (var (width, height) in new[] { (1, 1), (16, 16), (33, 17), (40, 21), (61, 47) })
            {
                var what = $"{format} alpha {alpha} {width}x{height}";
                var data = Encoded(new WebpEncoder { FileFormat = format }, width, height, frames, alpha);
                var unknown = WebpChunk("abcd", new byte[] { 1, 2, 3 });
                using var expected = Image.Load<Rgba32>(data);
                foreach (var sample in new[] { data, WebpFile(Join(WebpChunks(data)), unknown), Join(data, unknown) })
                {
                    using var stream = new MemoryStream(sample);
                    Assert.IsTrue(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits { MaxFrames = 10 }, out var image, out var error), what + ": " + error);
                    using (image) AssertSamePixels(expected, image, what);
                }
            }
        }

        [TestMethod]
        public void TheCopyOfAnAnimatedWebp_HoldsOnlyTheHeadersAndOnePictureForEachFrame()
        {
            var data = Encoded(new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }, 33, 17, 2, 255);
            var chunks = WebpChunks(data);
            var frames = chunks.Where(c => Encoding.ASCII.GetString(c, 0, 4) == "ANMF").ToArray();
            Assert.AreEqual(2, frames.Length);
            var unknown = WebpChunk("abcd", new byte[] { 1, 2, 3 });
            var picture = frames[0].AsSpan(24).ToArray();
            var longFrame = WebpChunk("ANMF", frames[0].AsSpan(8, 16).ToArray(), unknown, picture, picture, unknown);

            var sample = WebpFile(ChunkNamed(chunks, "VP8X"), unknown, ChunkNamed(chunks, "ANIM"), unknown, longFrame, unknown, frames[1], picture, unknown);

            Assert.AreEqual("VP8X10 ANIM6 ANMF[VP8L] ANMF[VP8L]", WebpLayout(DecoderBytes(sample)));
            using var expected = Image.Load<Rgba32>(data);
            using var stream = new MemoryStream(sample);
            Assert.IsTrue(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits { MaxFrames = 10 }, out var image, out var error), error);
            using (image) AssertSamePixels(expected, image, "animated");
        }

        [TestMethod]
        public void TheCopyOfAStillWebp_EndsWithItsPicture()
        {
            var still = Encoded(new WebpEncoder { FileFormat = WebpFileFormatType.Lossy }, 33, 17, 1, 90);
            Assert.AreEqual("VP8X10 ALPH VP8", WebpLayout(still));
            var chunks = WebpChunks(still);

            Assert.AreEqual("VP8X10 ALPH VP8", WebpLayout(DecoderBytes(WebpFile(Join(chunks), chunks[2], chunks[1]))));
            Assert.AreEqual("VP8", WebpLayout(DecoderBytes(WebpFile(chunks[2], chunks[2]))));
        }

        [TestMethod]
        public void WebpWithAnotherLayout_IsRefused()
        {
            var still = WebpChunks(Encoded(new WebpEncoder { FileFormat = WebpFileFormatType.Lossy }, 33, 17, 1, 90));
            byte[] vp8x = still[0], alph = still[1], vp8 = still[2];
            var animated = WebpChunks(Encoded(new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }, 33, 17, 2, 255));
            byte[] header = ChunkNamed(animated, "VP8X"), anim = ChunkNamed(animated, "ANIM"), frame = ChunkNamed(animated, "ANMF");
            byte[] frameFields = frame.AsSpan(8, 16).ToArray(), picture = frame.AsSpan(24).ToArray();
            var extra = new byte[8];

            AssertRefused(WebpFile(WebpChunk("VP8X", vp8x.AsSpan(8).ToArray(), extra), alph, vp8), "longer VP8X");
            AssertRefused(WebpFile(header, WebpChunk("ANIM", anim.AsSpan(8).ToArray(), extra), frame), "longer ANIM");
            AssertRefused(WebpFile(vp8x, vp8x, alph, vp8), "two VP8X");
            AssertRefused(WebpFile(alph, vp8), "ALPH without VP8X");
            AssertRefused(WebpFile(vp8x, alph, alph, vp8), "two ALPH");
            AssertRefused(WebpFile(vp8x, alph), "no bitstream");
            AssertRefused(WebpFile(header, anim, anim, frame), "two ANIM");
            AssertRefused(WebpFile(header, anim), "no frame");
            AssertRefused(WebpFile(header, anim, frame, WebpChunk("ANMF", frameFields)), "frame without a bitstream");
            AssertRefused(WebpFile(header, anim, frame, WebpChunk("ANMF", frameFields, alph, alph, picture)), "frame with two ALPH");
        }

        [TestMethod]
        public void AnimatedWebp_FramesLieWithinTheCanvas()
        {
            var chunks = WebpChunks(Encoded(new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }, 33, 17, 2, 255));
            byte[] header = ChunkNamed(chunks, "VP8X"), anim = ChunkNamed(chunks, "ANIM"), first = ChunkNamed(chunks, "ANMF");
            var still = WebpChunks(Encoded(new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }, 31, 15, 1, 255));
            var picture = still.First(c => Encoding.ASCII.GetString(c, 0, 4) == "VP8L");
            // position in units of two pixels, size less one, duration, flags
            byte[] Frame(byte x, byte y, byte width, byte height) =>
                WebpChunk("ANMF", new byte[] { x, 0, 0, y, 0, 0, (byte)(width - 1), 0, 0, (byte)(height - 1), 0, 0, 10, 0, 0, 0 }, picture);

            using (var stream = new MemoryStream(WebpFile(header, anim, first, Frame(1, 1, 31, 15))))
            {
                Assert.IsTrue(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits { MaxFrames = 10 }, out var image, out var error), "up to the edge: " + error);
                using (image) Assert.AreEqual(2, image.Frames.Count);
            }
            AssertRefused(WebpFile(header, anim, Frame(0, 0, 34, 15)), "wider than the canvas");
            AssertRefused(WebpFile(header, anim, Frame(0, 0, 31, 18)), "higher than the canvas");
            AssertRefused(WebpFile(header, anim, Frame(2, 0, 31, 15)), "beyond the right edge");
            AssertRefused(WebpFile(header, anim, Frame(0, 2, 31, 15)), "beyond the lower edge");
            AssertRefused(WebpFile(header, anim, first, Frame(2, 0, 31, 15)), "a later frame");
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void AnimatedWebp_ThePictureOfAFrameHasTheSizeOfTheFrame(bool lossy)
        {
            var encoder = new WebpEncoder { FileFormat = lossy ? WebpFileFormatType.Lossy : WebpFileFormatType.Lossless };
            var chunks = WebpChunks(Encoded(encoder, 33, 17, 2, 255));
            byte[] header = ChunkNamed(chunks, "VP8X"), anim = ChunkNamed(chunks, "ANIM"), first = ChunkNamed(chunks, "ANMF");
            var picture = WebpChunks(Encoded(encoder, 24, 12, 1, 255)).First(c => Encoding.ASCII.GetString(c, 0, 4) == (lossy ? "VP8 " : "VP8L"));
            byte[] Frame(byte width, byte height, params byte[][] content) =>
                WebpChunk("ANMF", Join(new byte[] { 0, 0, 0, 0, 0, 0, (byte)(width - 1), 0, 0, (byte)(height - 1), 0, 0, 10, 0, 0, 0 }, Join(content)));

            using (var stream = new MemoryStream(WebpFile(header, anim, first, Frame(24, 12, picture))))
            {
                Assert.IsTrue(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits { MaxFrames = 10 }, out var image, out var error), "the same size: " + error);
                using (image) Assert.AreEqual(2, image.Frames.Count);
            }
            AssertRefused(WebpFile(header, anim, Frame(23, 12, picture)), "another width");
            AssertRefused(WebpFile(header, anim, Frame(24, 11, picture)), "another height");
            AssertRefused(WebpFile(header, anim, first, Frame(25, 13, picture)), "a later frame");
            AssertRefused(WebpFile(header, anim, Frame(24, 12, WebpChunk(lossy ? "VP8 " : "VP8L", picture.AsSpan(8, 4).ToArray()))), "no complete header");
        }

        [TestMethod]
        public void PngHeader_IsValidatedWithoutACopyOfThePicture()
        {
            var (header, rows) = PngRows(1000, 700, 8, 2, false);
            var stored = new MemoryStream();
            using (var stream = new ZLibStream(stored, CompressionLevel.NoCompression, true)) stream.Write(rows);
            using var picture = new MemoryStream();
            picture.Write(PngFile(header, stored.ToArray()));
            Assert.IsTrue(ImageDecodeGuard.Validate(picture, new ImageDecodeLimits(), out var error), error);

            var before = GC.GetAllocatedBytesForCurrentThread();
            Assert.IsTrue(ImageDecodeGuard.Validate(picture, new ImageDecodeLimits(), out error), error);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.IsTrue(allocated < picture.Length / 2, $"{allocated} bytes for a picture of {picture.Length}");
        }

        // the caller's stream may or may not give access to its buffer
        [TestMethod]
        [DataRow("gif")]
        [DataRow("jpg")]
        [DataRow("png")]
        [DataRow("webp")]
        public void TheCopyIsTheSameForEveryKindOfStream(string format)
        {
            var picture = WithMetadata(format);
            var expected = DecoderBytes(picture);
            var data = Join(new byte[5], picture, new byte[3]);
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(path, picture);
                using var writable = new MemoryStream();
                writable.Write(picture);
                writable.Position = 0;
                using var file = File.OpenRead(path);
                var method = typeof(ImageDecodeGuard).GetMethod("DecoderInput", BindingFlags.NonPublic | BindingFlags.Static);
                foreach (var stream in new Stream[] { writable, new MemoryStream(data, 5, picture.Length, false, true), new MemoryStream(data, 5, picture.Length, false, false), file })
                {
                    using var input = (MemoryStream)method.Invoke(null, new object[] { new ImageDecodeLimits(), stream, true, null });
                    CollectionAssert.AreEqual(expected, input.ToArray());
                    Assert.AreEqual(0, stream.Position, "the stream is left where it was");
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public void Png_KeepsItsPixels()
        {
            foreach (var color in new[] { PngColorType.RgbWithAlpha, PngColorType.Rgb, PngColorType.Palette, PngColorType.Grayscale, PngColorType.GrayscaleWithAlpha })
            foreach (var interlace in new[] { PngInterlaceMode.None, PngInterlaceMode.Adam7 })
            foreach (var (width, height) in new[] { (1, 1), (33, 17), (300, 200) })
            {
                var what = $"{color} {interlace} {width}x{height}";
                var data = Encoded(new PngEncoder { ColorType = color, InterlaceMethod = interlace }, width, height, 1, 90);
                using var expected = Image.Load<Rgba32>(Encoded(new PngEncoder { ColorType = color }, width, height, 1, 90));
                using var stream = new MemoryStream(data);
                Assert.IsTrue(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits(), out var image, out var error), what + ": " + error);
                using (image) AssertSamePixels(expected, image, what);
            }
        }

        [TestMethod]
        public void AnimatedPng_IsReadAsItsDefaultImage()
        {
            var data = Encoded(new PngEncoder(), 40, 21, 3, 90);
            Assert.IsTrue(Holds(data, "acTL") && Holds(data, "fdAT"), "the sample is animated");
            using var expected = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, data);

            var input = DecoderBytes(data);
            foreach (var chunk in new[] { "acTL", "fcTL", "fdAT" }) Assert.IsFalse(Holds(input, chunk), chunk);

            foreach (var frames in new[] { 1, 10 })
            {
                using var stream = new MemoryStream(data);
                Assert.IsTrue(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits { MaxFrames = frames }, out var image, out var error), error);
                using (image) AssertSamePixels(expected, image, "MaxFrames " + frames);
            }
        }

        private static byte[] PngChunk(string name, byte[] payload)
        {
            var typed = Join(Encoding.ASCII.GetBytes(name), payload);
            var crc = uint.MaxValue;
            foreach (var b in typed)
            {
                crc ^= b;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
            var rv = Join(new byte[4], typed, new byte[4]);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(rv, payload.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(rv.AsSpan(rv.Length - 4), ~crc);
            return rv;
        }

        [TestMethod]
        public void PngWithAnotherLayout_IsRefused()
        {
            var data = WithMetadata("png");
            int At(string name) => data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(name)) - 4;
            byte[] Chunk(string name) => data.AsSpan(At(name), 12 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(At(name)))).ToArray();
            byte[] signature = data.AsSpan(0, 8).ToArray(), header = Chunk("IHDR"), pixels = Chunk("IDAT"), end = Chunk("IEND");
            using (var control = new MemoryStream(Join(signature, header, pixels, end)))
            {
                Assert.IsTrue(ImageDecodeGuard.TryLoad(control, new ImageDecodeLimits(), out var image, out var error), error);
                image.Dispose();
            }

            AssertRefused(Join(signature, header, header, pixels, end), "two IHDR");
            AssertRefused(Join(signature, PngChunk("IHDR", Join(header.AsSpan(8, 13).ToArray(), new byte[1])), pixels, end), "longer IHDR");
            AssertRefused(Join(signature, header, end), "no image data");
            pixels[^1] ^= 1;
            AssertRefused(Join(signature, header, pixels, end), "a wrong checksum of image data");
        }

        // the bytes of the only IDAT chunk, which has to be the last chunk before IEND
        private static byte[] ImageDataOf(byte[] png)
        {
            Assert.AreEqual(1, png.AsSpan().Count("IDAT"u8));
            var at = png.AsSpan().IndexOf("IDAT"u8) + 4;
            var rv = png.AsSpan(at, png.Length - at - 16).ToArray();
            Assert.IsTrue(png.AsSpan(at - 8).SequenceEqual(Join(PngChunk("IDAT", rv), PngChunk("IEND", Array.Empty<byte>()))), "one well-formed IDAT, then IEND");
            return rv;
        }

        // header of a picture and its rows (filter 0) without compression
        private static (byte[] Header, byte[] Rows) PngRows(int width, int height, byte depth, byte color, bool interlaced)
        {
            var header = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
            header[8] = depth;
            header[9] = color;
            header[12] = (byte)(interlaced ? 1 : 0);
            var bits = depth * (color switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 });
            // first column and row, then the steps between them
            var passes = interlaced
                ? new[] { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) }
                : new[] { (0, 0, 1, 1) };
            var rows = new MemoryStream();
            foreach (var (left, top, right, down) in passes)
            {
                var columns = Enumerable.Range(0, width).Count(x => x >= left && (x - left) % right == 0);
                if (columns == 0) continue;
                for (var y = top; y < height; y += down)
                {
                    rows.WriteByte(0);
                    for (var i = 0; i < (columns * bits + 7) / 8; i++) rows.WriteByte((byte)(i * 7 + y * 13));
                }
            }
            return (header, rows.ToArray());
        }

        private static byte[] Zlib(params byte[][] content)
        {
            var rv = new MemoryStream();
            using (var stream = new ZLibStream(rv, CompressionLevel.Optimal, true)) stream.Write(Join(content));
            return rv.ToArray();
        }

        private static byte[] PngFile(byte[] header, params byte[][] imageData)
        {
            var palette = header[9] == 3 ? PngChunk("PLTE", Enumerable.Range(0, 3 << header[8]).Select(x => (byte)(x * 5)).ToArray()) : Array.Empty<byte>();
            return Join(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, PngChunk("IHDR", header), palette,
                Join(imageData.Select(x => PngChunk("IDAT", x)).ToArray()), PngChunk("IEND", Array.Empty<byte>()));
        }

        [TestMethod]
        public void PngImageData_IsRebuiltFromExactlyTheRowsOfThePicture()
        {
            foreach (var (color, depths) in new[] { (0, new[] { 1, 2, 4, 8, 16 }), (2, new[] { 8, 16 }), (3, new[] { 1, 2, 4, 8 }), (4, new[] { 8, 16 }), (6, new[] { 8, 16 }) })
            foreach (var depth in depths)
            foreach (var interlaced in new[] { false, true })
            foreach (var (width, height) in new[] { (1, 1), (3, 5), (8, 8), (33, 17), (150, 70) })
            {
                var what = $"colour type {color}, depth {depth}, interlaced {interlaced}, {width}x{height}";
                var (header, rows) = PngRows(width, height, (byte)depth, (byte)color, interlaced);
                var data = PngFile(header, Zlib(rows));
                using var decoded = Image.Load(data);
                using var expected = decoded.CloneAs<Rgba32>();
                var stream = Zlib(rows);
                var samples = new[]
                {
                    data,
                    PngFile(header, stream.AsSpan(0, 5).ToArray(), Array.Empty<byte>(), stream.AsSpan(5).ToArray()),
                    PngFile(header, Join(stream, new byte[4])),
                    PngFile(header, Zlib(rows, new byte[50]))
                };
                foreach (var sample in samples)
                {
                    var imageData = ImageDataOf(DecoderBytes(sample));
                    CollectionAssert.AreEqual(new byte[4], imageData.AsSpan(imageData.Length - 4).ToArray(), what + ": the checksum is left at zero");
                    var inflated = new MemoryStream();
                    using (var source = new DeflateStream(new MemoryStream(imageData, 2, imageData.Length - 6), CompressionMode.Decompress)) source.CopyTo(inflated);
                    CollectionAssert.AreEqual(rows, inflated.ToArray(), what);

                    using var input = new MemoryStream(sample);
                    Assert.IsTrue(ImageDecodeGuard.TryLoad(input, new ImageDecodeLimits(), out var image, out var error), what + ": " + error);
                    using (image) AssertSamePixels(expected, image, what);
                }
            }
        }

        [TestMethod]
        public void PngWithIncompleteImageData_IsNotDecoded()
        {
            var (header, rows) = PngRows(33, 17, 8, 2, false);
            var wrongChecksum = Zlib(rows);
            wrongChecksum[^1] ^= 1;
            var samples = new[]
            {
                (PngFile(header, Zlib(rows.AsSpan(0, rows.Length - 1).ToArray())), "one byte short"),
                (PngFile(header, wrongChecksum), "a wrong checksum of the rows"),
                (PngFile(header, rows), "no zlib stream")
            }.ToList();
            // image data of about 8 KB, the size in which it is read
            for (var width = 8170; width < 8192; width++)
            {
                var (wide, row) = PngRows(width, 1, 8, 0, false);
                var stored = new MemoryStream();
                using (var stream = new ZLibStream(stored, CompressionLevel.NoCompression, true)) stream.Write(row);
                var imageData = stored.ToArray();
                imageData[^1] ^= 1;
                samples.Add((PngFile(wide, imageData), "a wrong checksum of a row of " + width));
            }
            foreach (var (data, what) in samples)
            {
                using var stream = new MemoryStream(data);
                Assert.IsTrue(ImageDecodeGuard.Validate(stream, new ImageDecodeLimits(), out var error), what + ": only the header is validated, " + error);
                stream.Position = 0;
                Assert.IsFalse(ImageDecodeGuard.TryLoad(stream, new ImageDecodeLimits(), out var image, out error), what);
                Assert.IsNull(image);
                Assert.AreEqual("Invalid image", error);
            }
        }

        [TestMethod]
        public void PngLimits_AreAppliedToTheHeaderBeforeThePixelsAreRead()
        {
            var (header, rows) = PngRows(33, 17, 8, 2, false);
            var data = PngFile(header, rows);
            foreach (var limits in new[] { new ImageDecodeLimits { MaxWidth = 32 }, new ImageDecodeLimits { MaxHeight = 16 }, new ImageDecodeLimits { MaxPixels = 560 } })
            {
                using var stream = new MemoryStream(data);
                Assert.IsFalse(ImageDecodeGuard.TryLoad(stream, limits, out var image, out var error));
                Assert.IsNull(image);
                Assert.AreEqual("Image dimensions too large", error);
            }
            Assert.IsFalse(Holds(DecoderBytes(PngFile(header, Zlib(rows)), false), "IDAT"), "the header is validated without the image data");
        }

        [TestMethod]
        public void Decode_ReturnsNoMetadataWhenItIsSkipped()
        {
            var method = typeof(ImageDecodeGuard).GetMethod("Decode", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            var options = new DecoderOptions { SkipMetadata = true };
            var data = WithMetadata("png");
            using (var control = Image.Load(data))
            {
                Assert.IsNotNull(control.Metadata.IccProfile, "the sample has an ICC profile");
            }

            using var stream = new MemoryStream(data);
            using var image = (Image)method.Invoke(null, new object[] { options, stream });
            AssertNoMetadata(image, "png");
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void StillWebpWithTransparency_IsDecoded(bool lossy)
        {
            using var img = new Image<Rgba32>(33, 17, new Rgba32(10, 120, 200, 128));
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            img.Metadata.ExifProfile = exif;
            using var ms = new MemoryStream();
            img.Save(ms, new WebpEncoder { FileFormat = lossy ? WebpFileFormatType.Lossy : WebpFileFormatType.Lossless });
            ms.Position = 0;

            Assert.IsTrue(ImageDecodeGuard.TryLoad(ms, new ImageDecodeLimits(), out var image, out var error), error);
            using (image)
            {
                Assert.AreEqual(33, image.Width);
                Assert.IsNull(image.Metadata.ExifProfile);
            }
        }

        [TestMethod]
        public void Bmp_IsNotDecoded()
        {
            var data = WithMetadata("bmp");
            var limits = new ImageDecodeLimits();

            using (var source = new MemoryStream(data))
            {
                Assert.IsFalse(ImageDecodeGuard.Validate(source, limits, out var extension, out var error));
                Assert.IsNull(extension);
                Assert.IsNotNull(error);
            }
            using (var source = new MemoryStream(data))
            {
                Assert.IsFalse(ImageDecodeGuard.TryLoad(source, limits, out var image, out _));
                Assert.IsNull(image);
            }
            using (var source = new MemoryStream(data))
            {
                var result = ImageDecodeGuard.Resize(source, 10, null, limits);
                Assert.IsNull(result.Resized);
                Assert.IsNotNull(result.Error);
                using (result.Buffered)
                {
                    CollectionAssert.AreEqual(data, ((MemoryStream)result.Buffered).ToArray());
                }
            }
        }
    }
}
