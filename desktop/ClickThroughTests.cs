using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DesktopGifRecorder
{
    internal static class ClickThroughTests
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint { public int X, Y; public NativePoint(Point p) { X = p.X; Y = p.Y; } }
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
        static string Describe(IntPtr window)
        {
            StringBuilder name = new StringBuilder(256), text = new StringBuilder(256);
            GetClassName(window, name, name.Capacity); GetWindowText(window, text, text.Capacity);
            return "handle=" + window.ToInt64() + ", class=" + name + ", title=" + text + ", visible=" + IsWindowVisible(window);
        }
        static void Require(bool condition, string message)
        {
            if (!condition) throw new Exception("Click-through test: " + message);
        }
        static void State(RecorderWindow frame, RecordingSession session, bool paused)
        {
            typeof(RecorderWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(frame, session);
            typeof(RecorderWindow).GetField("paused", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(frame, paused);
        }
        static IntPtr Hit(Point point) { return WindowFromPoint(new NativePoint(point)); }
        static IntPtr Root(Point point) { return GetAncestor(Hit(point), 2); }
        static IntPtr Coordinates(Point point)
        {
            return new IntPtr(unchecked((int)((point.X & 65535) | ((point.Y & 65535) << 16))));
        }
        static void Check(RecorderWindow frame, Form target, string phase)
        {
            Application.DoEvents(); frame.Refresh(); Application.DoEvents();
            Rectangle hole = frame.CaptureClientRectangle;
            Point[] points = new Point[] {
                new Point(hole.Left + hole.Width / 2, hole.Top + hole.Height / 2),
                new Point(hole.Left + 2, hole.Top + 2),
                new Point(hole.Right - 3, hole.Bottom - 3)
            };
            foreach (Point local in points)
            {
                Require(frame.Region != null && !frame.Region.IsVisible(local), phase + ": center remains in the native window region");
                Point screen = frame.PointToScreen(local);
                Require(Root(screen) == target.Handle, phase + ": the OS hit-test did not reach the underlying target; point=" + screen +
                    "; hit={" + Describe(Hit(screen)) + "}; root={" + Describe(Root(screen)) + "}; target={" + Describe(target.Handle) +
                    "}; frameBounds=" + frame.Bounds + "; targetBounds=" + target.Bounds + "; clientHole=" + hole);
                Require(SendMessage(frame.Handle, 0x84, IntPtr.Zero, Coordinates(screen)).ToInt64() == -1,
                    phase + ": interior WM_NCHITTEST did not return HTTRANSPARENT");
            }
            Point border = new Point(3, frame.ClientSize.Height / 2);
            Require(frame.Region.IsVisible(border), phase + ": draggable/resizable border was removed");
            Require(Root(frame.PointToScreen(border)) == frame.Handle, phase + ": the border no longer belongs to the recorder");
        }
        public static void Run(string output)
        {
            Directory.CreateDirectory(output);
            Rectangle screen = Screen.PrimaryScreen.WorkingArea;
            int width = Math.Min(720, screen.Width - 80), height = Math.Min(480, screen.Height - 140);
            using (Form target = new Form())
            using (RecorderWindow frame = new RecorderWindow())
            {
                target.Text = "Click-through self-test target"; target.FormBorderStyle = FormBorderStyle.None;
                target.StartPosition = FormStartPosition.Manual; frame.StartPosition = FormStartPosition.Manual;
                target.TopMost = true; target.ShowInTaskbar = false; target.BackColor = Color.White;
                target.Bounds = new Rectangle(screen.Left + 40, screen.Top + 40, width, height);
                Button button = new Button(); button.Text = "Underlying target"; button.SetBounds(60, 70, 150, 38); target.Controls.Add(button);
                // A headless --self-test launch uses STARTUPINFO.SW_HIDE, which
                // Windows can apply to the process's first top-level ShowWindow.
                // Toggle visibility once so the target is really present beneath
                // the frame, rather than testing clicks onto an invisible target.
                target.Show(); target.Hide(); target.Show(); target.BringToFront();
                frame.Bounds = target.Bounds; frame.Show(); frame.Bounds = target.Bounds; frame.BringToFront(); Application.DoEvents();
                try
                {
                    Check(frame, target, "idle");
                    Point buttonPoint = button.PointToScreen(new Point(button.Width / 2, button.Height / 2));
                    Require(Hit(buttonPoint) == button.Handle, "the underlying button does not receive the native hit-test");
                    // No capture worker is started: only the production state-dependent hit-test path is exercised.
                    RecordingSession session = new RecordingSession(frame.CaptureRectangle, Path.Combine(output, "unused-clickthrough.gif"));
                    State(frame, session, false); Check(frame, target, "recording");
                    State(frame, session, true); Check(frame, target, "paused");
                    State(frame, session, false); Check(frame, target, "resumed");
                    State(frame, null, false);
                    frame.Size = new Size(width - 100, height - 80); Check(frame, target, "resized");
                    frame.Location = new Point(target.Left + 30, target.Top + 20); Check(frame, target, "moved");
                    frame.Size = new Size(52, 76); Check(frame, target, "32x32 selection");
                }
                finally { State(frame, null, false); frame.Close(); target.Close(); }
            }
            File.WriteAllText(Path.Combine(output, "clickthrough-test-result.txt"),
                "PASS: native window-region hole, underlying button hit-test, idle/recording/pause/resume, move/resize/32x32, and clickable borders.\r\n", Encoding.UTF8);
        }
    }

    // Independent process used only by manual/Computer Use interaction checks.
    // It never injects input and does not inspect or control another application.
    internal static class ClickThroughDiagnosticProgram
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [STAThread]
        static int Main(string[] args)
        {
            string output = args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ct-diagnostic");
            try
            {
                try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); } catch { SetProcessDPIAware(); }
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                ClickThroughTests.Run(output); return 0;
            }
            catch (Exception ex) { Directory.CreateDirectory(output); File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString()); return 1; }
        }
    }

    internal static class ClickThroughFixtureProgram
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [STAThread]
        static int Main()
        {
            try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); } catch { SetProcessDPIAware(); }
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ClickThroughFixture()); return 0;
        }
    }

    internal sealed class ClickThroughFixture : Form
    {
        readonly Label clicks = new Label(), scrollState = new Label();
        readonly TextBox input = new TextBox();
        readonly Panel scroll = new Panel();
        int count;
        readonly string result = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clickthrough-result.txt");
        public ClickThroughFixture()
        {
            Text = "录制框点击测试"; Font = new Font("Microsoft YaHei UI", 10F);
            StartPosition = FormStartPosition.CenterScreen; Size = new Size(1000, 800); BackColor = Color.White;
            Label heading = new Label(); heading.Text = "在悬浮录制框内验证点击、输入和滚动";
            heading.SetBounds(130, 65, 720, 40); Controls.Add(heading);
            Button button = new Button(); button.Text = "测试点击"; button.SetBounds(140, 140, 160, 44);
            button.Click += delegate { count++; clicks.Text = "点击次数：" + count; Report("click"); }; Controls.Add(button);
            clicks.Text = "点击次数：0"; clicks.SetBounds(325, 150, 250, 35); Controls.Add(clicks);
            input.AccessibleName = "测试输入"; input.SetBounds(140, 210, 540, 35);
            input.TextChanged += delegate { Report("text"); }; Controls.Add(input);
            scroll.AccessibleName = "测试滚动区域"; scroll.BorderStyle = BorderStyle.FixedSingle;
            scroll.AutoScroll = true; scroll.SetBounds(140, 285, 650, 250);
            for (int i = 0; i < 30; i++)
            {
                Label line = new Label(); line.Text = "滚动测试内容 · 第 " + (i + 1) + " 行";
                line.SetBounds(15, i * 42 + 10, 560, 35); scroll.Controls.Add(line);
            }
            scroll.Scroll += delegate { Report("scroll"); };
            scroll.MouseWheel += delegate { BeginInvoke(new Action(delegate { Report("wheel"); })); };
            Controls.Add(scroll); scrollState.SetBounds(140, 550, 650, 35); Controls.Add(scrollState);
            Shown += delegate { Report("shown"); };
            FormClosed += delegate { Report("closed"); };
        }
        void Report(string action)
        {
            scrollState.Text = "滚动位置：" + (-scroll.AutoScrollPosition.Y);
            File.WriteAllText(result, "ProcessId=" + Process.GetCurrentProcess().Id + "\r\nClicks=" + count +
                "\r\nText=" + input.Text + "\r\nScroll=" + (-scroll.AutoScrollPosition.Y) + "\r\nLastEvent=" + action + "\r\n", Encoding.UTF8);
        }
    }
}
