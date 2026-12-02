using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace DesktopGifRecorder
{
    // Decode and manually composite the final GIF independently of the compressor.
    // Tests compare displayed pixels and cumulative timing, so duplicate-frame
    // removal and splitting a long delay are both valid without masking errors.
    internal static class CompressionTests
    {
        sealed class DisplayFrame
        {
            public byte[] Pixels;
            public long Delay;
        }
        sealed class Timeline
        {
            public int Width, Height, RawFrames, PartialFrames;
            public long Duration;
            public List<DisplayFrame> Frames = new List<DisplayFrame>();
        }
        static void Require(bool value, string message)
        {
            if (!value) throw new Exception("GIF compression test: " + message);
        }
        static bool Equal(byte[] first, byte[] second)
        {
            if (first.Length != second.Length) return false;
            for (int i = 0; i < first.Length; i++) if (first[i] != second[i]) return false;
            return true;
        }
        static byte[] Hash(string path)
        {
            using (FileStream input = File.OpenRead(path))
            using (SHA256 hash = SHA256.Create()) return hash.ComputeHash(input);
        }
        static string NewPath(string output, string name)
        {
            string path = Path.Combine(output, name);
            if (File.Exists(path)) File.Delete(path);
            return path;
        }
        static int Metadata(Imaging.BitmapMetadata metadata, string path, int fallback)
        {
            if (metadata == null) return fallback;
            object value = metadata.GetQuery(path);
            return value == null ? fallback : Convert.ToInt32(value);
        }
        static Timeline Decode(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            Require(bytes.Length >= 14 && bytes[bytes.Length - 1] == 0x3b, "output GIF is incomplete");
            Timeline timeline = new Timeline();
            timeline.Width = bytes[6] | bytes[7] << 8;
            timeline.Height = bytes[8] | bytes[9] << 8;
            byte[] canvas = new byte[timeline.Width * timeline.Height * 3];
            using (MemoryStream file = new MemoryStream(bytes, false))
            {
                Imaging.GifBitmapDecoder decoder = new Imaging.GifBitmapDecoder(file,
                    Imaging.BitmapCreateOptions.PreservePixelFormat, Imaging.BitmapCacheOption.OnLoad);
                foreach (Imaging.BitmapFrame frame in decoder.Frames)
                {
                    Imaging.BitmapMetadata metadata = (Imaging.BitmapMetadata)frame.Metadata;
                    int left = Metadata(metadata, "/imgdesc/Left", 0);
                    int top = Metadata(metadata, "/imgdesc/Top", 0);
                    int width = Metadata(metadata, "/imgdesc/Width", frame.PixelWidth);
                    int height = Metadata(metadata, "/imgdesc/Height", frame.PixelHeight);
                    int delay = Metadata(metadata, "/grctlext/Delay", 0);
                    int disposal = Metadata(metadata, "/grctlext/Disposal", 0);
                    Require(width > 0 && height > 0 && left >= 0 && top >= 0 &&
                        left + width <= timeline.Width && top + height <= timeline.Height, "frame rectangle is outside the canvas");
                    Require(frame.PixelWidth == width && frame.PixelHeight == height, "WIC decoded unexpected raw frame dimensions");
                    Require(delay >= 2 && delay <= 65535, "frame delay is outside the GIF limits");
                    Require(disposal <= 1, "delta-frame disposal clears earlier pixels");
                    Require(Metadata(metadata, "/grctlext/TransparencyFlag", 0) == 0, "opaque recording acquired transparency");
                    Imaging.FormatConvertedBitmap rgb = new Imaging.FormatConvertedBitmap(frame, Media.PixelFormats.Bgr32, null, 0);
                    byte[] pixels = new byte[width * height * 4]; rgb.CopyPixels(pixels, width * 4, 0);
                    for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
                    {
                        int source = (y * width + x) * 4, destination = ((top + y) * timeline.Width + left + x) * 3;
                        canvas[destination] = pixels[source]; canvas[destination + 1] = pixels[source + 1]; canvas[destination + 2] = pixels[source + 2];
                    }
                    timeline.RawFrames++;
                    if (left != 0 || top != 0 || width != timeline.Width || height != timeline.Height) timeline.PartialFrames++;
                    timeline.Duration += delay;
                    DisplayFrame previous = timeline.Frames.Count == 0 ? null : timeline.Frames[timeline.Frames.Count - 1];
                    if (previous != null && Equal(previous.Pixels, canvas)) previous.Delay += delay;
                    else timeline.Frames.Add(new DisplayFrame { Pixels = (byte[])canvas.Clone(), Delay = delay });
                }
            }
            Require(timeline.RawFrames > 0, "GIF has no decodable frame");
            return timeline;
        }
        static void SamePlayback(Timeline original, Timeline compressed)
        {
            Require(original.Width == compressed.Width && original.Height == compressed.Height, "compression changed the original pixel dimensions");
            Require(original.Duration == compressed.Duration, "compression changed the total animation duration");
            Require(original.Frames.Count == compressed.Frames.Count, "compression removed a visible change");
            for (int i = 0; i < original.Frames.Count; i++)
            {
                Require(original.Frames[i].Delay == compressed.Frames[i].Delay, "compression changed the displayed time for state " + i);
                Require(Equal(original.Frames[i].Pixels, compressed.Frames[i].Pixels), "compression changed colors or lost pixels in state " + i);
            }
        }
        static byte[] Picture(int variant)
        {
            using (Bitmap bitmap = new Bitmap(320, 180, PixelFormat.Format32bppArgb))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.White);
                Color[] colors = new Color[] { Color.FromArgb(12, 44, 80), Color.FromArgb(200, 48, 90),
                    Color.FromArgb(60, 180, 100), Color.FromArgb(245, 190, 30), Color.FromArgb(90, 80, 210) };
                for (int y = 0; y < 10; y++) for (int x = 0; x < 20; x++)
                    using (SolidBrush brush = new SolidBrush(colors[(x + 2 * y) % colors.Length]))
                        graphics.FillRectangle(brush, 4 + x * 15, 4 + y * 15, 8, 8);
                // A one-pixel change also exercises a 1x1 delta image.
                if (variant == 1) bitmap.SetPixel(213, 167, Color.FromArgb(15, 210, 240));
                if (variant == 2 || variant == 3)
                    using (SolidBrush brush = new SolidBrush(Color.FromArgb(15, 210, 240)))
                        graphics.FillRectangle(brush, 210, 162, 9, 6);
                if (variant == 3) bitmap.SetPixel(314, 176, Color.FromArgb(128, 17, 220));
                return GifStream.Encode(bitmap);
            }
        }
        static void CheckResult(CompressionResult result, string input, byte[] originalHash)
        {
            Require(File.Exists(input) && Equal(Hash(input), originalHash), "compression modified the source GIF");
            Require(File.Exists(result.Path), "compression result points to a missing file");
            Require(result.OriginalBytes == new FileInfo(input).Length, "reported original file size is inaccurate");
            Require(result.FinalBytes == new FileInfo(result.Path).Length, "reported final file size is inaccurate");
            Require(result.FinalBytes <= result.OriginalBytes, "compression returned a larger result");
        }
        // 目标大小：造一个明显超限的录屏样本，验证能压到目标内且播放时长不变。
        static void TestTargetSize(string output)
        {
            string input = NewPath(output, "target-source.gif"), candidate = NewPath(output, "target-result.gif");
            using (GifStream gif = new GifStream(input, 320, 180))
                for (int i = 0; i < 30; i++) gif.Write(Picture(i % 4), 5);
            byte[] originalHash = Hash(input);
            long original = new FileInfo(input).Length;
            long target = Math.Max(2048, original / 4);
            Timeline expected = Decode(input);
            int lastProgress = -1;
            CompressionResult result = GifCompressor.CompressToLimit(input, candidate, target, delegate(int progress)
            {
                Require(progress >= 0 && progress <= 100 && progress >= lastProgress, "target compression progress is invalid");
                lastProgress = progress;
            });
            Require(result.UsedCompression && result.Path == candidate, "target compression did not produce a file");
            Require(result.FinalBytes <= target, "target compression exceeded the size limit");
            Require(new FileInfo(candidate).Length == result.FinalBytes, "reported target result size is wrong");
            Timeline actual = Decode(candidate);
            Require(Math.Abs(actual.Duration - expected.Duration) <= 20, "target compression changed playback duration");
            Require(Equal(Hash(input), originalHash), "target compression modified the source GIF");
        }
        public static void Run(string output)
        {
            Directory.CreateDirectory(output);
            TestRepeatedAndPartialFrames(output);
            TestNoBenefit(output);
            TestLongDelay(output, 4, 16384, "compression-long-delay");
            TestLongDelay(output, 6, 30000, "compression-multiple-long-delays");
            TestCorruptInput(output);
            TestTargetSize(output);
            File.WriteAllText(Path.Combine(output, "compression-result.txt"),
                "PASS: repeat-frame reduction, 1x1/offset deltas, exact rendered pixels/colors/dimensions/timing, " +
                "no-benefit fallback, long-delay splitting, corrupt-input fallback, target-size reduction, source SHA256 unchanged, exact reported byte sizes.\r\n", Encoding.UTF8);
        }
        static void TestRepeatedAndPartialFrames(string output)
        {
            string input = NewPath(output, "compression-source.gif"), candidate = NewPath(output, "compression-result.gif");
            using (GifStream gif = new GifStream(input, 320, 180))
                for (int variant = 0; variant < 4; variant++)
                {
                    byte[] frame = Picture(variant);
                    for (int repeat = 0; repeat < 8; repeat++) gif.Write(frame, 5);
                }
            byte[] originalHash = Hash(input); Timeline expected = Decode(input);
            int lastProgress = -1, progressCalls = 0;
            CompressionResult result = GifCompressor.Compress(input, candidate, delegate(int progress)
            {
                Require(progress >= 0 && progress <= 100 && progress >= lastProgress, "compression progress is invalid");
                lastProgress = progress; progressCalls++;
            });
            CheckResult(result, input, originalHash);
            Require(result.UsedCompression && result.Path == candidate, "repeated screen content was not compressed");
            Require(result.FinalBytes < result.OriginalBytes / 2, "repeated/small-change sample was not materially reduced");
            Require(progressCalls > 0, "background compression did not report progress");
            Timeline actual = Decode(result.Path);
            Require(actual.PartialFrames > 0, "small changes were not stored as partial frames");
            Require(actual.RawFrames < expected.RawFrames, "identical frames were not merged");
            SamePlayback(expected, actual);
        }
        static void TestNoBenefit(string output)
        {
            string input = NewPath(output, "compression-single-source.gif"), candidate = NewPath(output, "compression-single-result.gif");
            using (GifStream gif = new GifStream(input, 320, 180)) gif.Write(Picture(0), 5);
            byte[] originalHash = Hash(input);
            CompressionResult result = GifCompressor.Compress(input, candidate, null);
            CheckResult(result, input, originalHash);
            Require(!result.UsedCompression && result.Path == input, "a single original frame should fall back when there is no size benefit");
            Require(!File.Exists(candidate), "unused compression output was not removed");
            SamePlayback(Decode(input), Decode(result.Path));
        }
        static void TestLongDelay(string output, int frameCount, int delay, string name)
        {
            string input = NewPath(output, name + "-source.gif"), candidate = NewPath(output, name + "-result.gif");
            byte[] picture = Picture(0);
            using (GifStream gif = new GifStream(input, 320, 180))
                for (int i = 0; i < frameCount; i++) gif.Write(picture, delay);
            byte[] originalHash = Hash(input);
            CompressionResult result = GifCompressor.Compress(input, candidate, null);
            CheckResult(result, input, originalHash);
            Require(result.UsedCompression, "long identical frames were not compressed");
            Timeline expected = Decode(input), actual = Decode(result.Path);
            Require(actual.Duration == (long)frameCount * delay, "merged GIF delay overflowed 65535 centiseconds");
            Require(actual.RawFrames > 1 && actual.RawFrames < frameCount, "long delays were not split into legal GIF frames");
            SamePlayback(expected, actual);
        }
        static void TestCorruptInput(string output)
        {
            string input = NewPath(output, "compression-corrupt-source.gif"), candidate = NewPath(output, "compression-corrupt-result.gif");
            File.WriteAllBytes(input, Encoding.ASCII.GetBytes("GIF89a-incomplete"));
            byte[] originalHash = Hash(input);
            CompressionResult result = GifCompressor.Compress(input, candidate, null);
            CheckResult(result, input, originalHash);
            Require(!result.UsedCompression && result.Path == input, "a damaged source should be preserved on failure");
            Require(!File.Exists(candidate), "failed compression left a partial candidate");
        }
    }
}
