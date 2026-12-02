using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace DesktopGifRecorder
{
    internal sealed class CompressionResult
    {
        public string Path;
        public long OriginalBytes, FinalBytes;
        public bool UsedCompression;
        public string Message;
    }

    internal static class FileSizeText
    {
        public static string Format(long bytes)
        {
            if (bytes <= 0) return "0 KB";
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("0.00") + " MB";
        }
    }

    internal static class GifCompressor
    {
        // 仅处理本录制器产生的全尺寸、不透明帧。每次只解码一帧，避免长录像
        // 经 GifBitmapDecoder.Frames 缓存后占用数 GB 内存。局部帧沿用原调色板。
        sealed class SourceFrame { public byte[] Data; public int Delay; public int Width, Height; public long Position, Length; }
        static byte[] Exact(BinaryReader reader, int count)
        {
            byte[] bytes = reader.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException("GIF 数据不完整。");
            return bytes;
        }
        static void Blocks(BinaryReader reader, BinaryWriter output)
        {
            while (true)
            {
                byte count = reader.ReadByte(); if (output != null) output.Write(count);
                if (count == 0) return;
                byte[] bytes = Exact(reader, count); if (output != null) output.Write(bytes);
            }
        }
        static IEnumerable<SourceFrame> ReadFrames(string path)
        {
            using (FileStream file = File.OpenRead(path))
            using (BinaryReader reader = new BinaryReader(file))
            {
                byte[] header = Exact(reader, 13);
                string signature = Encoding.ASCII.GetString(header, 0, 6);
                if (signature != "GIF89a" && signature != "GIF87a") throw new InvalidDataException("无法识别 GIF。");
                int width = header[6] | header[7] << 8, height = header[8] | header[9] << 8;
                byte[] global = (header[10] & 128) != 0 ? Exact(reader, 3 * (1 << ((header[10] & 7) + 1))) : new byte[0];
                int delay = 5; bool supported = true, anyFrame = false;
                while (true)
                {
                    byte marker = reader.ReadByte();
                    if (marker == 0x3b) { if (!anyFrame) throw new InvalidDataException("GIF 没有画面。"); yield break; }
                    if (marker == 0x21)
                    {
                        byte label = reader.ReadByte();
                        if (label == 0xf9)
                        {
                            if (reader.ReadByte() != 4) throw new InvalidDataException("无效帧信息。");
                            byte flags = reader.ReadByte(); delay = reader.ReadUInt16(); reader.ReadByte();
                            if (reader.ReadByte() != 0) throw new InvalidDataException("无效帧信息。");
                            supported = (flags & 1) == 0 && ((flags >> 2 & 7) <= 1);
                        }
                        else Blocks(reader, null);
                        continue;
                    }
                    if (marker != 0x2c) throw new InvalidDataException("无效图像块。");
                    byte[] descriptor = Exact(reader, 9);
                    int left = descriptor[0] | descriptor[1] << 8, top = descriptor[2] | descriptor[3] << 8;
                    int frameWidth = descriptor[4] | descriptor[5] << 8, frameHeight = descriptor[6] | descriptor[7] << 8;
                    if (!supported || left != 0 || top != 0 || width != frameWidth || height != frameHeight)
                        throw new InvalidDataException("此压缩方式仅支持录制器的原始画面。");
                    using (MemoryStream single = new MemoryStream())
                    using (BinaryWriter writer = new BinaryWriter(single))
                    {
                        writer.Write(header); writer.Write(global); writer.Write((byte)0x2c); writer.Write(descriptor);
                        if ((descriptor[8] & 128) != 0) writer.Write(Exact(reader, 3 * (1 << ((descriptor[8] & 7) + 1))));
                        writer.Write(reader.ReadByte()); Blocks(reader, writer); writer.Write((byte)0x3b); writer.Flush();
                        anyFrame = true;
                        yield return new SourceFrame { Data = single.ToArray(), Delay = Math.Max(2, delay), Width = width, Height = height, Position = file.Position, Length = file.Length };
                    }
                    delay = 5; supported = true;
                }
            }
        }
        static byte[] EncodeCrop(Imaging.BitmapSource source, System.Windows.Int32Rect rectangle)
        {
            Imaging.CroppedBitmap cropped = new Imaging.CroppedBitmap(source, rectangle);
            Imaging.GifBitmapEncoder encoder = new Imaging.GifBitmapEncoder();
            encoder.Frames.Add(Imaging.BitmapFrame.Create(cropped));
            using (MemoryStream bytes = new MemoryStream()) { encoder.Save(bytes); return bytes.ToArray(); }
        }
        static void WriteDelay(GifStream gif, byte[] frame, long delay, int left, int top)
        {
            while (delay > 65535)
            {
                int part = delay - 65535 == 1 ? 65534 : 65535;
                gif.Write(frame, part, left, top); delay -= part;
            }
            gif.Write(frame, (int)delay, left, top);
        }
        public static CompressionResult Compress(string input, string output, Action<int> progress)
        {
            if (string.Equals(System.IO.Path.GetFullPath(input), System.IO.Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("压缩输出不能覆盖原始文件。");
            long original = new FileInfo(input).Length;
            CompressionResult result = new CompressionResult { Path = input, OriginalBytes = original, FinalBytes = original, Message = "压缩收益不明显，已保留原始文件" };
            GifStream gif = null; bool created = false;
            try
            {
                byte[] previousPixels = null, pending = null;
                long pendingDelay = 0; int pendingLeft = 0, pendingTop = 0, lastProgress = -1;
                foreach (SourceFrame frame in ReadFrames(input))
                {
                    if (gif == null) { gif = new GifStream(output, frame.Width, frame.Height); created = true; }
                    using (MemoryStream single = new MemoryStream(frame.Data, false))
                    {
                        Imaging.GifBitmapDecoder decoder = new Imaging.GifBitmapDecoder(single, Imaging.BitmapCreateOptions.PreservePixelFormat, Imaging.BitmapCacheOption.OnLoad);
                        Imaging.BitmapFrame bitmap = decoder.Frames[0];
                        Imaging.FormatConvertedBitmap rgb = new Imaging.FormatConvertedBitmap(bitmap, Media.PixelFormats.Bgr32, null, 0);
                        int stride = checked(frame.Width * 4); byte[] pixels = new byte[checked(stride * frame.Height)]; rgb.CopyPixels(pixels, stride, 0);
                        int left = frame.Width, top = frame.Height, right = -1, bottom = -1;
                        if (previousPixels != null)
                        {
                            for (int y = 0; y < frame.Height; y++) for (int x = 0, i = y * stride; x < frame.Width; x++, i += 4)
                            {
                                if (pixels[i] == previousPixels[i] && pixels[i + 1] == previousPixels[i + 1] && pixels[i + 2] == previousPixels[i + 2]) continue;
                                left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y);
                            }
                        }
                        if (previousPixels != null && right < 0) pendingDelay += frame.Delay;
                        else
                        {
                            if (pending != null) WriteDelay(gif, pending, pendingDelay, pendingLeft, pendingTop);
                            pending = frame.Data; pendingLeft = pendingTop = 0; pendingDelay = frame.Delay;
                            if (previousPixels != null && (left > 0 || top > 0 || right < frame.Width - 1 || bottom < frame.Height - 1))
                            {
                                byte[] crop = EncodeCrop(bitmap, new System.Windows.Int32Rect(left, top, right - left + 1, bottom - top + 1));
                                if (crop.Length < pending.Length) { pending = crop; pendingLeft = left; pendingTop = top; }
                            }
                        }
                        previousPixels = pixels;
                    }
                    int percentage = (int)(frame.Position * 100 / frame.Length);
                    if (percentage != lastProgress && progress != null) { progress(percentage); lastProgress = percentage; }
                }
                if (gif == null || pending == null) throw new InvalidDataException("GIF 没有可压缩画面。");
                WriteDelay(gif, pending, pendingDelay, pendingLeft, pendingTop); gif.Dispose(); gif = null;
                long compressed = new FileInfo(output).Length;
                if (compressed < original)
                {
                    result.Path = output; result.FinalBytes = compressed; result.UsedCompression = true;
                    result.Message = FileSizeText.Format(original) + " → " + FileSizeText.Format(compressed);
                }
                return result;
            }
            catch (Exception ex) { result.Message = "压缩未完成，保留原始 GIF：" + ex.Message; return result; }
            finally
            {
                if (gif != null) { try { gif.Dispose(); } catch { } }
                if (created && !result.UsedCompression) { try { File.Delete(output); } catch { } }
            }
        }


        // ===== 目标大小压缩（默认 10 MB）=====
        public const long DefaultMaxBytes = 10L * 1024 * 1024;

        // 把单帧编码为指定颜色数的 GIF 帧；颜色数越少体积越小。
        static byte[] EncodeFrame(Bitmap bitmap, int colors)
        {
            Rectangle rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            BitmapData locked = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bitmap.Width * 4;
                byte[] pixels = new byte[stride * bitmap.Height];
                for (int y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), pixels, y * stride, stride);
                Imaging.BitmapSource source = Imaging.BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96,
                    Media.PixelFormats.Bgr32, null, pixels, stride);
                Imaging.BitmapPalette palette = new Imaging.BitmapPalette(source, colors);
                Imaging.FormatConvertedBitmap indexed = new Imaging.FormatConvertedBitmap(source, Media.PixelFormats.Indexed8, palette, 0);
                Imaging.GifBitmapEncoder encoder = new Imaging.GifBitmapEncoder();
                encoder.Frames.Add(Imaging.BitmapFrame.Create(indexed));
                using (MemoryStream output = new MemoryStream()) { encoder.Save(output); return output.ToArray(); }
            }
            finally { bitmap.UnlockBits(locked); }
        }

        // 按 step 抽帧、scale 缩放、colors 减色重新编码；被跳过的帧时长累加到下一帧，播放总时长不变。
        static void EncodeLossy(string input, string output, int step, int scalePercent, int colors, Action<int> progress)
        {
            using (Image image = Image.FromFile(input))
            {
                FrameDimension dimension = new FrameDimension(image.FrameDimensionsList[0]);
                int count = image.GetFrameCount(dimension);
                if (count < 1) throw new InvalidDataException("GIF 没有画面。");
                int[] delays = new int[count];
                try
                {
                    PropertyItem item = image.GetPropertyItem(0x5100);
                    byte[] raw = item.Value;
                    for (int i = 0; i < count && i * 4 + 3 < raw.Length; i++)
                        delays[i] = Math.Max(2, BitConverter.ToInt32(raw, i * 4) / 10);
                }
                catch { for (int i = 0; i < count; i++) delays[i] = 5; }

                int width = Math.Max(16, (int)Math.Round(image.Width * scalePercent / 100.0));
                int height = Math.Max(16, (int)Math.Round(image.Height * scalePercent / 100.0));
                using (GifStream gif = new GifStream(output, width, height))
                using (Bitmap canvas = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                using (Graphics graphics = Graphics.FromImage(canvas))
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    long carry = 0; byte[] lastFrame = null; int lastProgress = -1;
                    for (int i = 0; i < count; i++)
                    {
                        if (i % step != 0) { carry += delays[i]; continue; }
                        image.SelectActiveFrame(dimension, i);
                        graphics.Clear(Color.Transparent);
                        graphics.DrawImage(image, new Rectangle(0, 0, width, height));
                        byte[] frame = EncodeFrame(canvas, colors);
                        int delay = (int)Math.Min(65535, delays[i] + carry); carry = 0;
                        gif.Write(frame, delay);
                        lastFrame = frame;
                        int percent = (int)(i * 100L / count);
                        if (percent != lastProgress && progress != null) { progress(percent); lastProgress = percent; }
                    }
                    if (carry > 0 && lastFrame != null) gif.Write(lastFrame, (int)Math.Min(65535, carry));
                    gif.Finish();
                }
            }
        }

        // 目标：输出 <= maxBytes。先试无损；不够则从估算档位起逐级加码降帧/缩尺寸/减色。
        public static CompressionResult CompressToLimit(string input, string output, long maxBytes, Action<int> progress)
        {
            long original = new FileInfo(input).Length;
            CompressionResult fallback = new CompressionResult
            {
                Path = input, OriginalBytes = original, FinalBytes = original, UsedCompression = false,
                Message = "已保留原始 GIF（压缩未减小体积）"
            };
            if (maxBytes <= 0) maxBytes = DefaultMaxBytes;

            // 第一步：无损压缩，画质最好；若已达标直接采用。
            string lossless = output + ".lossless";
            try
            {
                CompressionResult plain = Compress(input, lossless, delegate(int p) { if (progress != null) progress(p / 2); });
                if (plain.UsedCompression && plain.FinalBytes <= maxBytes)
                {
                    File.Copy(lossless, output, true);
                    return new CompressionResult
                    {
                        Path = output, OriginalBytes = original, FinalBytes = plain.FinalBytes, UsedCompression = true,
                        Message = "无损压缩达标 · " + FileSizeText.Format(original) + " → " + FileSizeText.Format(plain.FinalBytes)
                    };
                }
            }
            catch { }
            finally { if (File.Exists(lossless)) { try { File.Delete(lossless); } catch { } } }

            // 第二步：有损迭代。按超出比例挑起始档位，避免小文件也做无谓的画质损失。
            double ratio = Math.Max(1.0, (double)original / maxBytes);
            int step = Math.Max(1, (int)Math.Ceiling(ratio * 0.7));
            int colors = ratio > 6 ? 64 : ratio > 2.5 ? 128 : 256;
            int scale = ratio > 10 ? 50 : ratio > 6 ? 65 : ratio > 3 ? 80 : 100;
            string bestPath = null; long bestBytes = long.MaxValue;
            for (int attempt = 0; attempt < 7; attempt++)
            {
                string candidate = output + ".try" + attempt;
                try
                {
                    EncodeLossy(input, candidate, step, scale, colors, delegate(int p) { if (progress != null) progress(50 + p / 2); });
                    long bytes = new FileInfo(candidate).Length;
                    if (bytes < bestBytes)
                    {
                        if (bestPath != null) { try { File.Delete(bestPath); } catch { } }
                        bestPath = candidate; bestBytes = bytes;
                    }
                    else { try { File.Delete(candidate); } catch { } }
                    if (bytes <= maxBytes)
                    {
                        File.Copy(candidate, output, true);
                        try { File.Delete(candidate); } catch { }
                        if (bestPath == candidate) bestPath = null;
                        string how = step > 1 ? "抽帧" : scale < 100 ? "缩尺寸" : colors < 256 ? "减色" : "重编码";
                        return new CompressionResult
                        {
                            Path = output, OriginalBytes = original, FinalBytes = bytes, UsedCompression = true,
                            Message = "目标 10 MB 内达标（" + how + "）· " + FileSizeText.Format(original) + " → " + FileSizeText.Format(bytes)
                        };
                    }
                }
                catch { try { File.Delete(candidate); } catch { } }
                step = Math.Min(64, step * 2);
                colors = Math.Max(16, colors / 2);
                scale = Math.Max(30, (int)(scale * 0.8));
            }
            if (bestPath != null)
            {
                File.Copy(bestPath, output, true);
                try { File.Delete(bestPath); } catch { }
                return new CompressionResult
                {
                    Path = output, OriginalBytes = original, FinalBytes = bestBytes, UsedCompression = bestBytes < original,
                    Message = "已压到 " + FileSizeText.Format(bestBytes) + "，仍略超目标 " + FileSizeText.Format(maxBytes)
                };
            }
            return fallback;
        }
    }
}
