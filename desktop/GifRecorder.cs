using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace DesktopGifRecorder
{
    internal static class NativeCapture
    {
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sx, int sy, uint operation);
        public static void Copy(Graphics graphics, Rectangle region)
        {
            IntPtr screen = GetDC(IntPtr.Zero), destination = graphics.GetHdc();
            try
            {
                // .NET Framework 的 CopyFromScreen 拒绝组合枚举；直接调用系统 BitBlt，
                // 同时捕获屏幕上可见的分层窗口和弹出菜单。
                if (!BitBlt(destination, 0, 0, region.Width, region.Height, screen, region.X, region.Y, 0x40cc0020))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { graphics.ReleaseHdc(destination); ReleaseDC(IntPtr.Zero, screen); }
        }
    }
    internal static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [STAThread]
        static int Main(string[] args)
        {
            // 所有窗口坐标及截图均使用物理像素，多显示器不使用系统的位图缩放。
            try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); }
            catch { SetProcessDPIAware(); }
            if (args.Length >= 2 && args[0] == "--self-test")
            {
                try { SelfTest.Run(args[1]); return 0; }
                catch (Exception ex) { Directory.CreateDirectory(args[1]); File.WriteAllText(Path.Combine(args[1], "failure.txt"), ex.ToString()); return 1; }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new RecorderWindow());
            return 0;
        }
    }

    // 将 WIC 生成的独立 GIF 图像块流式拼成动画。每帧独立 256 色调色板，
    // 不降分辨率，也不把所有截图留在内存；LZW 使用 Windows 自带编码器。
    internal sealed class GifStream : IDisposable
    {
        readonly FileStream stream;
        readonly BinaryWriter writer;
        readonly int width, height;
        bool finished;
        public int Frames { get; private set; }
        public int DurationCs { get; private set; }
        public long BytesWritten { get { return stream.Position; } }
        public GifStream(string path, int width, int height)
        {
            if (width < 2 || height < 2 || width > 65535 || height > 65535) throw new ArgumentOutOfRangeException("width");
            this.width = width; this.height = height;
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
            writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes("GIF89a")); writer.Write((ushort)width); writer.Write((ushort)height);
            writer.Write((byte)0x70); writer.Write((byte)0); writer.Write((byte)0);
            writer.Write(new byte[] { 0x21, 0xff, 11 }); writer.Write(Encoding.ASCII.GetBytes("NETSCAPE2.0"));
            writer.Write(new byte[] { 3, 1, 0, 0, 0 });
        }
        public static byte[] Encode(Bitmap bitmap)
        {
            Rectangle rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            BitmapData locked = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bitmap.Width * 4;
                byte[] pixels = new byte[stride * bitmap.Height];
                for (int y = 0; y < bitmap.Height; y++) Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), pixels, y * stride, stride);
                Imaging.BitmapSource source = Imaging.BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96, Media.PixelFormats.Bgr32, null, pixels, stride);
                Imaging.BitmapPalette palette = new Imaging.BitmapPalette(source, 256);
                Imaging.FormatConvertedBitmap indexed = new Imaging.FormatConvertedBitmap(source, Media.PixelFormats.Indexed8, palette, 0);
                Imaging.GifBitmapEncoder encoder = new Imaging.GifBitmapEncoder();
                encoder.Frames.Add(Imaging.BitmapFrame.Create(indexed));
                using (MemoryStream output = new MemoryStream()) { encoder.Save(output); return output.ToArray(); }
            }
            finally { bitmap.UnlockBits(locked); }
        }
        public void Write(byte[] frame, int delayCs)
        {
            Write(frame, delayCs, 0, 0);
        }
        public void Write(byte[] frame, int delayCs, int left, int top)
        {
            if (finished) throw new InvalidOperationException("GIF 已结束。");
            if (frame.Length < 14 || frame[0] != 'G' || frame[1] != 'I' || frame[2] != 'F') throw new InvalidDataException("无效的 GIF 帧。");
            int frameWidth = frame[6] | frame[7] << 8, frameHeight = frame[8] | frame[9] << 8;
            if (left < 0 || top < 0 || frameWidth < 1 || frameHeight < 1 || left + frameWidth > width || top + frameHeight > height)
                throw new InvalidDataException("GIF 局部画面超出范围。");
            if (Frames == 0 && (left != 0 || top != 0 || frameWidth != width || frameHeight != height))
                throw new InvalidDataException("GIF 第一帧必须覆盖整个画面。");
            int position = 13, paletteStart = 0, paletteBits = frame[10] & 7;
            if ((frame[10] & 0x80) != 0) { paletteStart = position; position += 3 * (1 << (paletteBits + 1)); }
            while (position < frame.Length && frame[position] == 0x21)
            {
                position += 2;
                while (position < frame.Length) { int n = frame[position++]; if (n == 0) break; position += n; }
            }
            if (position + 10 > frame.Length || frame[position] != 0x2c) throw new InvalidDataException("GIF 缺少图像块。");
            int descriptor = position, flags = frame[position + 9]; position += 10;
            if ((flags & 0x80) != 0) { paletteBits = flags & 7; paletteStart = position; position += 3 * (1 << (paletteBits + 1)); }
            if (paletteStart == 0) throw new InvalidDataException("GIF 缺少调色板。");
            int imageStart = position;
            if (position >= frame.Length) throw new InvalidDataException("GIF 缺少像素数据。");
            position++; // LZW 最小码长
            while (position < frame.Length) { int n = frame[position++]; if (n == 0) break; position += n; }
            if (position > frame.Length) throw new InvalidDataException("GIF 像素数据不完整。");
            delayCs = Math.Max(2, Math.Min(65535, delayCs));
            writer.Write(new byte[] { 0x21, 0xf9, 4, 4 }); writer.Write((ushort)delayCs); writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((byte)0x2c); writer.Write((ushort)left); writer.Write((ushort)top); writer.Write((ushort)frameWidth); writer.Write((ushort)frameHeight);
            writer.Write((byte)(0x80 | (flags & 0x40) | paletteBits));
            writer.Write(frame, paletteStart, 3 * (1 << (paletteBits + 1)));
            writer.Write(frame, imageStart, position - imageStart);
            Frames++; DurationCs += delayCs;
        }
        public void Finish() { if (!finished) { writer.Write((byte)0x3b); writer.Flush(); finished = true; } }
        public void Dispose() { try { Finish(); } finally { writer.Dispose(); } }
    }

    internal sealed class RecordingSession
    {
        readonly object gate = new object();
        readonly Stopwatch clock = new Stopwatch();
        readonly ManualResetEventSlim wake = new ManualResetEventSlim(true);
        Rectangle region;
        bool stopped, paused, completed;
        Thread worker;
        readonly string output;
        long fileBytes;
        public event Action<string, Exception> Completed;
        public int Frames;
        public long FileBytes { get { return Interlocked.Read(ref fileBytes); } }
        public RecordingSession(Rectangle region, string output) { this.region = region; this.output = output; }
        public double Seconds { get { lock (gate) return clock.Elapsed.TotalSeconds; } }
        public void Move(Rectangle rectangle) { lock (gate) region = new Rectangle(rectangle.Location, region.Size); }
        public void Start()
        {
            lock (gate) clock.Start();
            worker = new Thread(Run); worker.IsBackground = true; worker.SetApartmentState(ApartmentState.STA); worker.Start();
        }
        public void Pause(bool value)
        {
            lock (gate) { if (completed || stopped) return; paused = value; if (value) { clock.Stop(); wake.Reset(); } else { clock.Start(); wake.Set(); } }
        }
        public void Stop() { lock (gate) { if (completed) return; stopped = true; clock.Stop(); wake.Set(); } }
        void Run()
        {
            Exception error = null;
            try
            {
                Size size; lock (gate) size = region.Size;
                using (GifStream gif = new GifStream(output, size.Width, size.Height))
                {
                    Interlocked.Exchange(ref fileBytes, gif.BytesWritten);
                    byte[] previous = null; int previousCs = 0;
                    while (true)
                    {
                        wake.Wait();
                        Rectangle rectangle; double now; bool done;
                        lock (gate) { done = stopped; rectangle = region; now = clock.Elapsed.TotalSeconds; if (paused && !stopped) continue; }
                        if (done && previous != null) break;
                        int currentCs = (int)Math.Round(now * 100);
                        using (Bitmap bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
                        {
                            using (Graphics g = Graphics.FromImage(bitmap))
                            {
                                NativeCapture.Copy(g, rectangle);
                            }
                            // 实际捕获间隔决定帧延时，慢机器也不会生成加速播放的 GIF。
                            byte[] encoded = GifStream.Encode(bitmap);
                            if (previous != null) { gif.Write(previous, currentCs - previousCs); Interlocked.Exchange(ref fileBytes, gif.BytesWritten); }
                            previous = encoded; previousCs = currentCs; Interlocked.Increment(ref Frames);
                        }
                        double elapsed; lock (gate) elapsed = clock.Elapsed.TotalSeconds - now;
                        int rest = (int)Math.Max(0, 50 - elapsed * 1000);
                        if (rest > 0) Thread.Sleep(rest);
                    }
                    int endCs; lock (gate) endCs = (int)Math.Round(clock.Elapsed.TotalSeconds * 100);
                    if (previous != null) gif.Write(previous, endCs - previousCs);
                    else throw new InvalidOperationException("录制时间太短，没有录到画面。");
                    gif.Finish(); Interlocked.Exchange(ref fileBytes, gif.BytesWritten);
                }
            }
            catch (Exception ex) { error = ex; }
            lock (gate) { completed = true; clock.Stop(); wake.Dispose(); }
            Action<string, Exception> callback = Completed;
            if (callback != null) callback(output, error);
        }
    }

    internal sealed class RecorderWindow : Form
    {
        const int Edge = 10, HeaderHeight = 34, FooterHeight = 10;
        readonly Color rose = Color.FromArgb(208, 43, 116), pale = Color.FromArgb(255, 241, 248), ink = Color.FromArgb(85, 41, 65);
        readonly Label title = new Label(), status = new Label(), fileSize = new Label();
        readonly Button compress = new Button();
        readonly ToolTip hints = new ToolTip();
        readonly Button start = new Button(), pause = new Button(), stop = new Button(), close = new Button();
        readonly NumericUpDown widthInput = new NumericUpDown(), heightInput = new NumericUpDown();
        readonly Label widthLabel = new Label(), heightLabel = new Label();
        readonly ControlWindow toolbar = new ControlWindow();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        RecordingSession session;
        bool paused, finishing, updating, closeAfterStop;
        string pendingFile;
        long lastFileBytes;
        string sizeSummary = "已录 GIF 文件大小";
        protected override bool ShowWithoutActivation { get { return true; } }
        public RecorderWindow()
        {
            Text = "GIF 桌面录制"; FormBorderStyle = FormBorderStyle.None; TopMost = true; ShowInTaskbar = true;
            // 中间使用实际窗口空洞，不依赖颜色键透明和默认命中测试来实现跨应用穿透。
            BackColor = pale;
            Font = new Font("Microsoft YaHei UI", 9F); ForeColor = ink;
            DoubleBuffered = true; MinimumSize = new Size(52, 76); AutoScaleMode = AutoScaleMode.None; StartPosition = FormStartPosition.Manual;
            toolbar.Text = "GIF 录制控制"; toolbar.BackColor = pale; toolbar.ForeColor = ink; toolbar.Font = Font;
            toolbar.Size = new Size(460, 84); toolbar.AutoScaleMode = AutoScaleMode.None;
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(920, area.Width - 32), Math.Min(650, area.Height - 48));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            title.Text = "GIF 录制"; title.AutoSize = false; title.BackColor = pale;
            status.BackColor = pale; status.AutoSize = false;
            fileSize.BackColor = pale; fileSize.TextAlign = ContentAlignment.MiddleRight; fileSize.AccessibleName = "GIF 文件大小";
            fileSize.Font = new Font(Font.FontFamily, 8F); fileSize.AutoEllipsis = true;
            SetupButton(compress, "压缩 GIF", false);
            hints.SetToolTip(compress, "录制结束后点这里压缩当前 GIF，保留原尺寸和颜色；静止画面通常能缩小更多。");
            widthLabel.Text = "宽"; heightLabel.Text = "高"; widthLabel.BackColor = heightLabel.BackColor = pale;
            foreach (NumericUpDown input in new NumericUpDown[] { widthInput, heightInput })
            {
                input.Minimum = 32; input.Maximum = 16000; input.BorderStyle = BorderStyle.FixedSingle; input.BackColor = Color.White; input.ForeColor = ink;
                input.ValueChanged += ChangeDimensions; toolbar.Controls.Add(input);
            }
            SetupButton(start, "开始", true); SetupButton(pause, "暂停", false); SetupButton(stop, "结束", false); SetupButton(close, "×", false);
            pause.Enabled = stop.Enabled = false;
            start.Click += delegate { StartRecording(); }; pause.Click += delegate { TogglePause(); }; stop.Click += delegate { FinishRecording(false); };
            compress.Click += delegate { CompressCurrent(); };
            close.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { title, close });
            toolbar.Controls.AddRange(new Control[] { status, widthLabel, heightLabel, start, pause, stop, compress, fileSize });
            title.MouseDown += DragWindow; status.MouseDown += DragWindow;
            toolbar.MouseDown += DragWindow;
            SizeChanged += delegate { LayoutControls(); }; LocationChanged += delegate { UpdateCaptureRegion(); };
            timer.Interval = 150; timer.Tick += delegate { UpdateStatus(); }; timer.Start();
            LayoutControls(); UpdateStatus();
            Shown += delegate { toolbar.Show(this); PositionToolbar(); };
        }
        void SetupButton(Button button, string text, bool primary)
        {
            button.Text = text; button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderSize = 0;
            button.BackColor = primary ? rose : Color.FromArgb(250, 222, 237); button.ForeColor = primary ? Color.White : ink;
            button.Cursor = Cursors.Hand; button.TabStop = true;
        }
        internal Rectangle CaptureClientRectangle { get { return new Rectangle(Edge, HeaderHeight, ClientSize.Width - Edge * 2, ClientSize.Height - HeaderHeight - FooterHeight); } }
        internal Rectangle CaptureRectangle { get { return RectangleToScreen(CaptureClientRectangle); } }

        void UpdateFrameRegion()
        {
            Region frame = new Region(ClientRectangle);
            frame.Exclude(CaptureClientRectangle);
            Region previous = Region;
            Region = frame;
            if (previous != null) previous.Dispose();
        }
        
        void LayoutControls()
        {
            if (ClientSize.Width < 1) return;
            title.SetBounds(12, 5, Math.Max(0, ClientSize.Width - 55), 24); close.SetBounds(ClientSize.Width - 36, 3, 29, 26);
            widthLabel.SetBounds(12, 9, 24, 22); widthInput.SetBounds(38, 6, 72, 25);
            heightLabel.SetBounds(124, 9, 24, 22); heightInput.SetBounds(150, 6, 72, 25);
            compress.SetBounds(232, 5, 104, 27); fileSize.SetBounds(337, 5, 112, 27);
            status.SetBounds(12, 44, 214, 32);
            start.SetBounds(232, 40, 67, 34); pause.SetBounds(307, 40, 67, 34); stop.SetBounds(382, 40, 67, 34);
            if (!updating)
            {
                updating = true;
                widthInput.Value = Math.Min(widthInput.Maximum, Math.Max(widthInput.Minimum, ClientSize.Width - 2 * Edge));
                heightInput.Value = Math.Min(heightInput.Maximum, Math.Max(heightInput.Minimum, ClientSize.Height - HeaderHeight - FooterHeight));
                updating = false;
            }
            UpdateFrameRegion(); UpdateCaptureRegion(); PositionToolbar(); Invalidate();
        }
        void PositionToolbar()
        {
            if (toolbar.IsDisposed) return;
            Rectangle screen = Screen.FromRectangle(Bounds).WorkingArea;
            int x = Math.Max(screen.Left, Math.Min(Right - toolbar.Width, screen.Right - toolbar.Width));
            int y = Bottom + toolbar.Height <= screen.Bottom ? Bottom : Top - toolbar.Height;
            // 优先放在框外；窗口太大时仍把控制条保持在屏幕上。
            toolbar.Location = new Point(x, Math.Max(screen.Top, Math.Min(y, screen.Bottom - toolbar.Height)));
        }
        void UpdateCaptureRegion() { if (session != null && !finishing) session.Move(CaptureRectangle); PositionToolbar(); }
        void ChangeDimensions(object sender, EventArgs args)
        {
            if (updating || session != null || finishing) return;
            Size = new Size((int)widthInput.Value + Edge * 2, (int)heightInput.Value + HeaderHeight + FooterHeight);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            using (SolidBrush brush = new SolidBrush(pale))
            {
                e.Graphics.FillRectangle(brush, 0, 0, Width, HeaderHeight);
                e.Graphics.FillRectangle(brush, 0, Height - FooterHeight, Width, FooterHeight);
                e.Graphics.FillRectangle(brush, 0, 0, Edge, Height); e.Graphics.FillRectangle(brush, Width - Edge, 0, Edge, Height);
            }
            using (Pen pen = new Pen(session == null || paused ? rose : Color.FromArgb(242, 60, 90), 2))
                e.Graphics.DrawRectangle(pen, Edge - 2, HeaderHeight - 2, Width - Edge * 2 + 3, Height - HeaderHeight - FooterHeight + 3);
            using (Pen pen = new Pen(Color.FromArgb(229, 165, 199))) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
        void StartRecording()
        {
            if (session != null || finishing) return;
            if (pendingFile != null && File.Exists(pendingFile)) { SaveRecording(pendingFile); return; }
            Rectangle bounds = CaptureRectangle;
            if (!SystemInformation.VirtualScreen.Contains(bounds))
            {
                MessageBox.Show(this, "请把录制框完整放在屏幕范围内再开始。", "调整录制范围", MessageBoxButtons.OK, MessageBoxIcon.Information); return;
            }
            pendingFile = Path.Combine(Path.GetTempPath(), "desktop-gif-" + Guid.NewGuid().ToString("N") + ".gif");
            session = new RecordingSession(bounds, pendingFile); session.Completed += SessionCompleted;
            lastFileBytes = 0; sizeSummary = "已录 GIF 文件大小"; closeAfterStop = false;
            widthInput.Enabled = heightInput.Enabled = start.Enabled = false; pause.Enabled = stop.Enabled = true; paused = false;
            session.Start(); UpdateStatus(); Invalidate();
        }
        void TogglePause()
        {
            if (session == null || finishing) return;
            paused = !paused; session.Pause(paused); pause.Text = paused ? "继续" : "暂停"; UpdateStatus(); Invalidate();
        }
        void FinishRecording(bool closeAfter)
        {
            if (session == null || finishing) return;
            closeAfterStop = closeAfter; finishing = true; pause.Enabled = stop.Enabled = false;
            compress.Enabled = false;
            status.Text = "正在完成 GIF…"; session.Stop();
        }
        void SessionCompleted(string path, Exception error)
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(new Action(delegate
            {
                lastFileBytes = session.FileBytes;
                session = null; paused = false; pause.Text = "暂停";
                pause.Enabled = stop.Enabled = false;
                if (error != null)
                {
                    finishing = false; start.Enabled = widthInput.Enabled = heightInput.Enabled = compress.Enabled = true;
                    status.Text = "录制未完成";
                    MessageBox.Show(this, "录制未完成：" + error.Message + "\n已写出的临时文件（如可用）：\n" + path, "录制提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    pendingFile = null; start.Text = "开始";
                    return;
                }
                lastFileBytes = new FileInfo(path).Length; UpdateFileSize();
                pendingFile = path; start.Text = "保存"; compress.Enabled = true;
                finishing = false; start.Enabled = widthInput.Enabled = heightInput.Enabled = true;
                status.Text = "已录制 · 可压缩或保存";
                if (closeAfterStop) { SaveRecording(path); if (!IsDisposed && IsHandleCreated) Close(); }
            }));
        }
        void UpdateFileSize()
        {
            fileSize.Text = FileSizeText.Format(lastFileBytes); hints.SetToolTip(fileSize, sizeSummary);
        }
        void CompressCurrent()
        {
            if (session != null || finishing)
            {
                MessageBox.Show(this, "请先结束录制，再压缩。", "压缩 GIF", MessageBoxButtons.OK, MessageBoxIcon.Information); return;
            }
            if (pendingFile == null || !File.Exists(pendingFile))
            {
                MessageBox.Show(this, "还没有录好的 GIF。请先调整范围、点“开始”录制，再点“结束”。", "压缩 GIF", MessageBoxButtons.OK, MessageBoxIcon.Information); return;
            }
            string path = pendingFile;
            pendingFile = null; start.Text = "开始"; lastFileBytes = 0; sizeSummary = "已录 GIF 文件大小";
            UpdateFileSize(); status.Text = "已打开压缩窗口"; toolbar.Hide();
            string leftover;
            using (CompressionWindow window = new CompressionWindow(path)) { window.ShowDialog(this); leftover = window.LeftOverFile; }
            toolbar.Show(); PositionToolbar();
            if (leftover != null && File.Exists(leftover))
            {
                pendingFile = leftover; start.Text = "保存"; lastFileBytes = new FileInfo(leftover).Length;
                sizeSummary = "压缩结果已保留"; UpdateFileSize(); status.Text = "压缩结果已保留 · 点击保存";
            }
            else status.Text = "压缩完成 · 可再次录制";
            Invalidate();
        }

        void SaveRecording(string path)
        {
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "保存录制的 GIF"; dialog.Filter = "GIF 动图 (*.gif)|*.gif"; dialog.DefaultExt = "gif";
                dialog.AddExtension = true; dialog.FileName = "录制-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".gif";
                dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    try { File.Copy(path, dialog.FileName, true); File.Delete(path); pendingFile = null; start.Text = "开始"; status.Text = sizeSummary == "已录 GIF 文件大小" ? "已保存 · 可再次录制" : sizeSummary; }
                    catch (Exception ex) { MessageBox.Show(this, "保存失败：" + ex.Message + "\n录制文件保留在：\n" + path); start.Text = "保存"; status.Text = "点击保存重试"; }
                }
                else
                {
                    status.Text = "已保留录制 · 点击保存";
                    pendingFile = path; start.Text = "保存";
                }
            }
        }
        void UpdateStatus()
        {
            if (session != null) lastFileBytes = session.FileBytes;
            UpdateFileSize();
            if (finishing) return;
            if (session == null) { if (pendingFile == null && lastFileBytes == 0) status.Text = "拖动边框调整范围 · 原尺寸 / 20 FPS"; return; }
            TimeSpan time = TimeSpan.FromSeconds(session.Seconds);
            status.Text = (paused ? "已暂停  " : "● 录制中  ") + time.ToString(@"mm\:ss") + "  ·  " + session.Frames + " 帧";
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (finishing && session == null) { e.Cancel = true; closeAfterStop = true; return; }
            if (session != null)
            {
                e.Cancel = true; closeAfterStop = true; if (!finishing) FinishRecording(true);
            }
            else if (pendingFile != null && File.Exists(pendingFile))
            {
                // 关闭时保留未保存的 GIF，避免无声丢失。
                MessageBox.Show(this, "尚未另存的录制已保留在：\n" + pendingFile, "录制文件已保留");
            }
            base.OnFormClosing(e);
        }
        protected override void OnFormClosed(FormClosedEventArgs e) { timer.Dispose(); hints.Dispose(); toolbar.Dispose(); base.OnFormClosed(e); }
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        void DragWindow(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xa1, new IntPtr(2), IntPtr.Zero); } }
        protected override void WndProc(ref Message message)
        {
            const int WM_NCHITTEST = 0x84;
            if (message.Msg == 0x21)
            {
                // 点录制控制按钮保持目标应用激活；输入尺寸时允许正常获取焦点。
                Point client = PointToClient(Cursor.Position);
                message.Result = new IntPtr(3); return;
            }
            if (message.Msg == WM_NCHITTEST)
            {
                long coordinates = message.LParam.ToInt64();
                Point p = PointToClient(new Point(unchecked((short)(coordinates & 65535)), unchecked((short)((coordinates >> 16) & 65535))));
                // Region 已让中心完全不属于录制器窗口；额外兜底，不把中心报为 HTCLIENT。
                if (CaptureClientRectangle.Contains(p)) { message.Result = new IntPtr(-1); return; }
                int hit = 1;
                if (session == null && !finishing)
                {
                    bool left = p.X < 7, right = p.X >= Width - 7, top = p.Y < 5, bottom = p.Y >= Height - 7;
                    hit = top && left ? 13 : top && right ? 14 : bottom && left ? 16 : bottom && right ? 17 : left ? 10 : right ? 11 : top ? 12 : bottom ? 15 : 1;
                }
                if (hit == 1 && p.Y < HeaderHeight && p.X > 370 && p.X < Width - 40) hit = 2;
                message.Result = new IntPtr(hit); return;
            }
            base.WndProc(ref message);
        }
    }

    internal sealed class CompressionWindow : Form
    {
        readonly string source;
        readonly Label status = new Label(), before = new Label(), after = new Label(), ratio = new Label(), targetLabel = new Label(), targetHint = new Label();
        readonly NumericUpDown target = new NumericUpDown();
        readonly ProgressBar bar = new ProgressBar();
        readonly Button save = new Button(), close = new Button();
        readonly Color rose = Color.FromArgb(208, 43, 116), pale = Color.FromArgb(255, 241, 248), ink = Color.FromArgb(85, 41, 65);
        CompressionResult result;
        bool saved, busy;
        public string LeftOverFile { get; private set; }

        public CompressionWindow(string source)
        {
            this.source = source;
            Text = "GIF 压缩"; FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(430, 290);
            BackColor = pale; ForeColor = ink; Font = new Font("Microsoft YaHei UI", 9F);
            MaximizeBox = MinimizeBox = false; ShowInTaskbar = false; TopMost = true;
            status.AutoSize = false; status.SetBounds(20, 12, 390, 26); status.Text = "准备压缩…";
            bar.SetBounds(20, 44, 390, 18); bar.Minimum = 0; bar.Maximum = 100; bar.Value = 0;
            before.AutoSize = false; before.SetBounds(20, 76, 390, 22); before.Text = "压缩前  " + FileSizeText.Format(new FileInfo(source).Length);
            after.AutoSize = false; after.SetBounds(20, 102, 390, 22); after.Text = "压缩后  …";
            ratio.AutoSize = false; ratio.SetBounds(20, 128, 390, 22); ratio.Text = "";
            targetLabel.AutoSize = false; targetLabel.SetBounds(20, 162, 116, 26); targetLabel.Text = "目标大小（MB）";
            target.Minimum = 1; target.Maximum = 500; target.Value = 10; target.DecimalPlaces = 0;
            target.BorderStyle = BorderStyle.FixedSingle; target.BackColor = Color.White; target.SetBounds(140, 159, 80, 26);
            targetHint.AutoSize = false; targetHint.SetBounds(230, 162, 180, 26); targetHint.Text = "自动降帧 / 缩尺寸 / 减色";
            Style(save, true); save.SetBounds(20, 205, 180, 40); save.Enabled = false; save.Text = "保存 GIF";
            Style(close, false); close.SetBounds(230, 205, 180, 40); close.Text = "关闭";
            save.Click += delegate { Save(); };
            close.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { status, bar, before, after, ratio, targetLabel, target, targetHint, save, close });
            Shown += delegate { Start(); };
        }
        void Style(Button b, bool primary)
        {
            b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0;
            b.BackColor = primary ? rose : Color.FromArgb(250, 222, 237);
            b.ForeColor = primary ? Color.White : ink; b.Cursor = Cursors.Hand;
        }
        void Start()
        {
            busy = true; target.Enabled = false;
            long maxBytes = (long)(target.Value * 1024 * 1024);
            string output = Path.Combine(Path.GetTempPath(), "desktop-gif-compressed-" + Guid.NewGuid().ToString("N") + ".gif");
            Thread worker = new Thread(delegate()
            {
                CompressionResult local;
                try
                {
                    local = GifCompressor.CompressToLimit(source, output, maxBytes, delegate(int percent)
                    {
                        if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(delegate
                        {
                            bar.Value = Math.Max(0, Math.Min(100, percent));
                            status.Text = "正在压缩… " + percent + "%";
                        }));
                    });
                }
                catch (Exception ex)
                {
                    local = new CompressionResult { Path = source, OriginalBytes = new FileInfo(source).Length, FinalBytes = new FileInfo(source).Length, Message = "压缩未完成，已保留原文件：" + ex.Message };
                }
                if (IsDisposed || !IsHandleCreated)
                {
                    if (local.UsedCompression) { try { File.Delete(output); } catch { } }
                    return;
                }
                BeginInvoke(new Action(delegate { Apply(local); }));
            });
            worker.IsBackground = true; worker.SetApartmentState(ApartmentState.STA); worker.Start();
        }
        void Apply(CompressionResult r)
        {
            result = r; busy = false; bar.Value = 100;
            before.Text = "压缩前  " + FileSizeText.Format(r.OriginalBytes);
            after.Text = "压缩后  " + FileSizeText.Format(r.FinalBytes);
            double pct = r.OriginalBytes > 0 ? (1 - (double)r.FinalBytes / r.OriginalBytes) * 100 : 0;
            if (r.UsedCompression)
            {
                ratio.Text = "缩小 " + pct.ToString("0.0") + "% · " + r.Message;
                status.Text = r.FinalBytes <= (long)(target.Value * 1024 * 1024) ? "压缩完成 · 已在目标大小内" : "压缩完成 · 仍略超目标";
            }
            else { ratio.Text = r.Message; status.Text = "压缩完成"; }
            save.Enabled = true;
        }
        void Save()
        {
            if (result == null || busy) return;
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Title = "保存压缩后的 GIF"; d.Filter = "GIF 动图 (*.gif)|*.gif"; d.DefaultExt = "gif";
                d.AddExtension = true; d.FileName = "压缩-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".gif";
                d.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    File.Copy(result.Path, d.FileName, true);
                    if (result.UsedCompression) File.Delete(result.Path);
                    File.Delete(source);
                    saved = true; save.Enabled = false; status.Text = "已保存到：" + d.FileName;
                }
                catch (Exception ex) { MessageBox.Show(this, "保存失败：" + ex.Message + "\n文件仍在：\n" + result.Path); }
            }
        }
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (!saved) LeftOverFile = result != null ? result.Path : source;
            base.OnFormClosed(e);
        }
    }

    internal sealed class ControlWindow : Form
    {
        public ControlWindow() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x21)
            {
                Point p = PointToClient(Cursor.Position);
                if (p.Y >= 34 || p.X >= 232) { message.Result = new IntPtr(3); return; }
            }
            base.WndProc(ref message);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e); using (Pen pen = new Pen(Color.FromArgb(229, 165, 199))) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    internal static class SelfTest
    {
        static void Require(bool value, string message) { if (!value) throw new Exception(message); }
        public static void Run(string output)
        {
            Directory.CreateDirectory(output);
            string gifPath = Path.Combine(output, "native-encoder.gif");
            if (File.Exists(gifPath)) File.Delete(gifPath);
            using (GifStream gif = new GifStream(gifPath, 320, 180))
            {
                for (int i = 0; i < 12; i++)
                {
                    using (Bitmap bitmap = new Bitmap(320, 180, PixelFormat.Format32bppArgb))
                    using (Graphics g = Graphics.FromImage(bitmap))
                    {
                        g.Clear(i % 2 == 0 ? Color.White : Color.FromArgb(230, 245, 255));
                        using (SolidBrush b = new SolidBrush(Color.FromArgb(i * 20, 30, 180))) g.FillRectangle(b, i * 20, 35, 60, 60);
                        using (Font font = new Font("Microsoft YaHei UI", 15)) g.DrawString("高清 GIF · " + i, font, Brushes.Black, 10, 130);
                        gif.Write(GifStream.Encode(bitmap), 5);
                    }
                }
                Require(gif.Frames == 12 && gif.DurationCs == 60, "流式帧数或时长不正确");
            }
            using (FileStream file = File.OpenRead(gifPath))
            {
                Imaging.GifBitmapDecoder decoder = new Imaging.GifBitmapDecoder(file, Imaging.BitmapCreateOptions.PreservePixelFormat, Imaging.BitmapCacheOption.OnLoad);
                Require(decoder.Frames.Count == 12, "无法解码所有帧");
                int delay = 0;
                for (int i = 0; i < decoder.Frames.Count; i++)
                {
                    Imaging.BitmapFrame frame = decoder.Frames[i];
                    Require(frame.PixelWidth == 320 && frame.PixelHeight == 180, "输出尺寸被缩放");
                    Imaging.BitmapMetadata metadata = (Imaging.BitmapMetadata)frame.Metadata;
                    delay += Convert.ToInt32(metadata.GetQuery("/grctlext/Delay"));
                }
                Require(delay == 60, "GIF 播放时长不正确");
            }
            using (RecorderWindow window = new RecorderWindow())
            {
                window.Size = new Size(52, 76);
                Require(window.CaptureRectangle.Size == new Size(32, 32), "控制条限制了小尺寸选区");
                Require(FileSizeText.Format(0) == "0 KB" && FileSizeText.Format(2048) == "2.0 KB", "大小显示格式不正确");
                Control compressControl = (Control)typeof(RecorderWindow).GetField("compress", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
                Require(compressControl is Button, "压缩控件必须是可点击按钮");
                Require(compressControl.Text.Contains("压缩"), "压缩按钮文字不正确");
            }
            TestCapture(output, false); TestCapture(output, true);
            CompressionTests.Run(output);
            ClickThroughTests.Run(output);
            File.WriteAllText(Path.Combine(output, "result.txt"), "PASS: native GIF encode/decode; 32x32 region; real screen capture; pause/resume; immediate stop; live/final file size; lossless GIF compression; long delays; fallback; target-size reduction; click-through region and hit testing.\r\n", Encoding.UTF8);
        }
        static void TestCapture(string output, bool immediate)
        {
            string path = Path.Combine(output, immediate ? "immediate-stop.gif" : "screen-capture.gif");
            if (File.Exists(path)) File.Delete(path);
            using (ControlWindow target = new ControlWindow())
            using (ManualResetEventSlim done = new ManualResetEventSlim(false))
            {
                Rectangle screen = Screen.PrimaryScreen.WorkingArea;
                target.BackColor = Color.FromArgb(40, 200, 80); target.Size = new Size(320, 180);
                target.StartPosition = FormStartPosition.Manual;
                target.Location = new Point(screen.Left + 24, screen.Top + 24); target.Show(); target.Hide(); target.Show(); target.Refresh(); Application.DoEvents();
                Thread.Sleep(40); // 等待桌面合成提交，避免首帧仍是测试窗出现前的画面。
                Exception error = null;
                RecordingSession recording = new RecordingSession(target.Bounds, path);
                recording.Completed += delegate(string file, Exception ex) { error = ex; done.Set(); };
                recording.Start();
                if (!immediate)
                {
                    Thread.Sleep(250); Require(recording.FileBytes > 32, "录制中没有更新已录文件大小"); recording.Pause(true); double frozen = recording.Seconds;
                    Thread.Sleep(300); Require(Math.Abs(recording.Seconds - frozen) < .015, "暂停仍在累计时长");
                    recording.Pause(false); Thread.Sleep(250);
                }
                recording.Stop(); Require(done.Wait(10000), "截图线程未能结束");
                if (error != null) throw new Exception("真实桌面截图失败", error);
                Require(recording.FileBytes == new FileInfo(path).Length, "实时文件字节数与最终 GIF 不一致");
                recording.Pause(true); recording.Pause(false); recording.Stop(); // 已完成时不会访问释放的同步对象
                using (FileStream file = File.OpenRead(path))
                {
                    Imaging.GifBitmapDecoder decoder = new Imaging.GifBitmapDecoder(file, Imaging.BitmapCreateOptions.PreservePixelFormat, Imaging.BitmapCacheOption.OnLoad);
                    Require(decoder.Frames.Count > 0, "快速停止丢失全部画面");
                    int duration = 0;
                    foreach (Imaging.BitmapFrame frame in decoder.Frames) duration += Convert.ToInt32(((Imaging.BitmapMetadata)frame.Metadata).GetQuery("/grctlext/Delay"));
                    Require(duration >= 2 && (immediate || duration < 75), "暂停时间被写入 GIF");
                    Imaging.FormatConvertedBitmap rgb = new Imaging.FormatConvertedBitmap(decoder.Frames[0], Media.PixelFormats.Bgr32, null, 0);
                    byte[] pixel = new byte[4]; rgb.CopyPixels(new System.Windows.Int32Rect(160, 90, 1, 1), pixel, 4, 0);
                    Require(pixel[1] > 150 && pixel[2] < 100, "截图未录到目标界面的实际颜色");
                }
                target.Close();
            }
        }
    }
}

