using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Freefall.Desktop
{
    // These narrow, click-through decorations never activate or intercept
    // application input. Use capture exclusion where the OS supports it.
    internal sealed class TakeoverIndicator : IDisposable
    {
        internal const string WindowTitle = "Freefall Agent 正在操作电脑";
        internal const string EdgeTitle = "Freefall Agent 边缘泛光";
        private readonly List<IndicatorWindow> edges = new List<IndicatorWindow>();
        private readonly Timer timer = new Timer { Interval = 25 };
        private IndicatorWindow pointer;
        private Rectangle[] displays = new Rectangle[0];
        private int elapsedTicks;
        private Point lastPointer;
        private NotifyIcon fallback;
        private readonly bool forceCompatibility;
        internal string LastFailure { get; private set; }
        internal bool CompatibilityMode { get; private set; }

        internal TakeoverIndicator(bool forceCompatibility = false)
        {
            this.forceCompatibility = forceCompatibility;
            timer.Tick += (sender, args) =>
            {
                try
                {
                    if (++elapsedTicks >= 40)
                    {
                        elapsedTicks = 0;
                        var current = DisplayBounds();
                        if (!current.SequenceEqual(displays))
                        {
                            Hide();
                            Show();
                            return;
                        }
                    }
                    MovePointer();
                }
                catch (Win32Exception error) { ShowFallback(error.Message); }
            };
        }

        internal bool Show()
        {
            if (timer.Enabled) return true;
            if (fallback != null && fallback.Visible) return false;
            var exclude = !forceCompatibility && SupportsCaptureExclusion();
            try
            {
                CreateDecorations(exclude);
                return true;
            }
            catch (Exception error)
            {
                if (!(error is Win32Exception || error is ExternalException)) throw;
                var reason = error.Message;
                // Older WGC releases and some Win10 DWM drivers reject
                // display affinity on layered windows. The four narrow strips
                // and compact banner can still be displayed without it.
                Hide();
                if (exclude)
                {
                    try { CreateDecorations(false); return true; }
                    catch (Exception fallbackError)
                    {
                        if (!(fallbackError is Win32Exception || fallbackError is ExternalException)) throw;
                        reason = fallbackError.Message;
                    }
                }
                ShowFallback(reason);
                return false;
            }
        }

        private void CreateDecorations(bool exclude)
        {
            CompatibilityMode = !exclude;
            displays = DisplayBounds();
            foreach (var bounds in displays)
            {
                var scale = ScreenScale(bounds);
                var thickness = Math.Min(Math.Min(bounds.Width, bounds.Height) / 3, Math.Max(16, (int)(32 * scale)));
                var strips = new[] {
                    new Rectangle(0, 0, bounds.Width, thickness),
                    new Rectangle(0, bounds.Height - thickness, bounds.Width, thickness),
                    new Rectangle(0, thickness, thickness, bounds.Height - 2 * thickness),
                    new Rectangle(bounds.Width - thickness, thickness, thickness, bounds.Height - 2 * thickness)
                };
                foreach (var strip in strips)
                {
                    using (var pixels = DrawGlow(bounds.Size, strip, thickness))
                    {
                        var destination = new Rectangle(bounds.X + strip.X, bounds.Y + strip.Y, strip.Width, strip.Height);
                        var edge = new IndicatorWindow(EdgeTitle, destination);
                        edges.Add(edge);
                        edge.Present(pixels, exclude);
                    }
                }
                using (var artwork = DrawBanner(scale))
                {
                    var position = new Rectangle(bounds.X + (bounds.Width - artwork.Width) / 2, bounds.Y + (int)(10 * scale), artwork.Width, artwork.Height);
                    var banner = new IndicatorWindow(WindowTitle, position);
                    edges.Add(banner);
                    banner.Present(artwork, exclude);
                }
            }
            lastPointer = Cursor.Position;
            pointer = new IndicatorWindow("Freefall Agent 光标", new Rectangle(lastPointer.X - 24, lastPointer.Y - 24, 64, 64));
            using (var artwork = DrawPointer()) pointer.Present(artwork, exclude);
            elapsedTicks = 0;
            timer.Start();
        }

        private static float ScreenScale(Rectangle bounds)
        {
            try
            {
                uint x, y;
                var monitor = MonitorFromPoint(bounds.Location, 2);
                if (GetDpiForMonitor(monitor, 0, out x, out y) == 0) return Math.Max(1f, x / 96f);
            }
            catch (EntryPointNotFoundException) { }
            return 1f;
        }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

        private static bool SupportsCaptureExclusion()
        {
            return SupportsCaptureExclusion(Program.WindowsBuildNumber());
        }

        internal static bool SupportsCaptureExclusion(string buildNumber)
        {
            int build;
            return int.TryParse(buildNumber, out build) && build >= 19041;
        }

        private void ShowFallback(string reason)
        {
            Hide();
            LastFailure = reason;
            // A taskbar notification-area indicator is compatible with old
            // Win10 and cannot cover the application being controlled.
            if (fallback == null) fallback = new NotifyIcon { Icon = SystemIcons.Information,
                Text = "Freefall Agent 正在操作电脑 · 连按两次 Esc 停止任务" };
            fallback.Visible = true;
        }

        internal void Hide()
        {
            timer.Stop();
            if (pointer != null) { pointer.Dispose(); pointer = null; }
            foreach (var edge in edges) edge.Dispose();
            edges.Clear();
            if (fallback != null) fallback.Visible = false;
        }

        public void Dispose() { Hide(); timer.Dispose(); if (fallback != null) fallback.Dispose(); }

        private static Rectangle[] DisplayBounds()
        {
            return Screen.AllScreens.Select(screen => screen.Bounds).OrderBy(r => r.X).ThenBy(r => r.Y).ToArray();
        }

        private void MovePointer()
        {
            var point = Cursor.Position;
            if (point == lastPointer) return;
            pointer.Move(new Point(point.X - 24, point.Y - 24));
            lastPointer = point;
        }

        private static Bitmap DrawGlow(Size size, Rectangle strip, int glow)
        {
            var image = new Bitmap(strip.Width, strip.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TranslateTransform(-strip.X, -strip.Y);
                for (var i = glow - 1; i >= 0; i--)
                {
                    var strength = 1f - (float)i / glow;
                    var alpha = (int)(150 * strength * strength);
                    var bounds = new RectangleF(i + .5f, i + .5f, size.Width - 2 * i - 1, size.Height - 2 * i - 1);
                    using (var gradient = new LinearGradientBrush(bounds, Color.FromArgb(alpha, 39, 162, 255),
                        Color.FromArgb(alpha, 114, 90, 242), 35f))
                    using (var pen = new Pen(gradient, 1.2f)) g.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                }
            }
            return image;
        }

        private static Bitmap DrawBanner(float scale)
        {
            var image = new Bitmap((int)(370 * scale), (int)(48 * scale), PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var font = new Font("Microsoft YaHei UI", 14 * scale, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var emphasis = new Font(font, FontStyle.Bold))
                using (var text = new SolidBrush(Color.White))
                using (var hint = new SolidBrush(Color.FromArgb(210, 225, 246)))
                using (var dot = new SolidBrush(Color.FromArgb(105, 211, 255)))
                {
                    const string label = "Agent 正在操作电脑";
                    const string instruction = "连按两次 Esc 停止任务";
                    var labelWidth = g.MeasureString(label, emphasis).Width;
                    var hintWidth = g.MeasureString(instruction, font).Width;
                    var width = 62 * scale + labelWidth + hintWidth;
                    var height = 38 * scale;
                    var pill = new RectangleF((image.Width - width) / 2, 3 * scale, width, height);
                    using (var shadow = DesktopTheme.Rounded(new RectangleF(pill.X, pill.Y + 3 * scale, width, height), height / 2))
                    using (var shadowBrush = new SolidBrush(Color.FromArgb(50, 16, 35, 70))) g.FillPath(shadowBrush, shadow);
                    using (var shape = DesktopTheme.Rounded(pill, height / 2))
                    using (var fill = new SolidBrush(Color.FromArgb(239, 20, 39, 72)))
                    using (var border = new Pen(Color.FromArgb(190, 102, 188, 255), scale))
                    {
                        g.FillPath(fill, shape);
                        g.DrawPath(border, shape);
                    }
                    g.FillEllipse(dot, pill.X + 13 * scale, pill.Y + 15 * scale, 8 * scale, 8 * scale);
                    var labelX = pill.X + 29 * scale;
                    var hintX = labelX + labelWidth + 13 * scale;
                    var y = pill.Y + (height - font.GetHeight(g)) / 2;
                    g.DrawString(label, emphasis, text, labelX, y);
                    using (var separator = new Pen(Color.FromArgb(130, 176, 207, 248), scale))
                        g.DrawLine(separator, hintX - 6 * scale, pill.Y + 10 * scale, hintX - 6 * scale, pill.Bottom - 10 * scale);
                    g.DrawString(instruction, font, hint, hintX, y);
                }
            }
            return image;
        }

        private static Bitmap DrawPointer()
        {
            var image = new Bitmap(64, 64, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var outer = new Pen(Color.FromArgb(45, 48, 150, 255), 7)) g.DrawEllipse(outer, 7, 7, 34, 34);
                using (var fill = new SolidBrush(Color.FromArgb(42, 42, 143, 255))) g.FillEllipse(fill, 9, 9, 30, 30);
                using (var ring = new Pen(Color.FromArgb(220, 47, 140, 248), 2)) g.DrawEllipse(ring, 9, 9, 30, 30);
                // An attached Freefall sparkle follows the real OS pointer.
                // The pointer hotspot and any application-specific cursor remain intact.
                using (var badge = new SolidBrush(Color.FromArgb(246, 36, 110, 225))) g.FillEllipse(badge, 34, 32, 19, 19);
                using (var outline = new Pen(Color.White, 1.4f)) g.DrawEllipse(outline, 34, 32, 19, 19);
                using (var brush = new SolidBrush(Color.White))
                    g.FillPolygon(brush, new[] { new PointF(43.5f, 35), new PointF(45.5f, 40), new PointF(50, 41.5f),
                        new PointF(45.5f, 43), new PointF(43.5f, 48), new PointF(42, 43), new PointF(37, 41.5f), new PointF(42, 40) });
            }
            return image;
        }

        private sealed class IndicatorWindow : NativeWindow, IDisposable
        {
            private const int Popup = unchecked((int)0x80000000);
            private const int OverlayStyles = 0x08000000 | 0x00080000 | 0x00000080 | 0x00000020 | 0x00000008;
            private const uint ExcludeFromCapture = 0x11;
            private static readonly IntPtr Topmost = new IntPtr(-1);
            private readonly Rectangle bounds;

            internal IndicatorWindow(string title, Rectangle bounds)
            {
                this.bounds = bounds;
                CreateHandle(new CreateParams { Caption = title, Style = Popup, ExStyle = OverlayStyles,
                    X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height });
            }

            internal void Present(Bitmap image, bool exclude)
            {
                var screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) throw new Win32Exception();
                var memoryDc = IntPtr.Zero;
                var bitmap = IntPtr.Zero;
                var previous = IntPtr.Zero;
                try
                {
                    memoryDc = CreateCompatibleDC(screenDc);
                    if (memoryDc == IntPtr.Zero) throw new Win32Exception();
                    bitmap = image.GetHbitmap(Color.FromArgb(0));
                    previous = SelectObject(memoryDc, bitmap);
                    if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new Win32Exception();
                    var destination = bounds.Location;
                    var size = bounds.Size;
                    var source = Point.Empty;
                    var blend = new Blend { Op = 0, Alpha = 255, Format = 1 };
                    if (!UpdateLayeredWindow(Handle, screenDc, ref destination, ref size, memoryDc, ref source, 0, ref blend, 2))
                        throw new Win32Exception();
                    // On some Windows 10 versions the layered bitmap has to
                    // exist before DWM can apply the exclusion. Verify it
                    // while the window is still hidden, then show the window.
                    uint affinity;
                    if (exclude && (!SetWindowDisplayAffinity(Handle, ExcludeFromCapture) ||
                        !GetWindowDisplayAffinity(Handle, out affinity) || affinity != ExcludeFromCapture))
                        throw new Win32Exception();
                    if (!SetWindowPos(Handle, Topmost, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010 | 0x0040))
                        throw new Win32Exception();
                }
                finally
                {
                    if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memoryDc, previous);
                    if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                    if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }

            internal void Move(Point point)
            {
                if (!SetWindowPos(Handle, Topmost, point.X, point.Y, 0, 0, 0x0010 | 0x0001)) throw new Win32Exception();
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; } // HTTRANSPARENT
                if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; } // MA_NOACTIVATE
                base.WndProc(ref m);
            }

            public void Dispose() { if (Handle != IntPtr.Zero) DestroyHandle(); }

            [StructLayout(LayoutKind.Sequential, Pack = 1)]
            private struct Blend { internal byte Op, Flags, Alpha, Format; }
            [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
            [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
            [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr window);
            [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
            [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
            [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
            [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
            [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
            [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destinationDc,
                ref Point destination, ref Size size, IntPtr sourceDc, ref Point source, uint colorKey, ref Blend blend, uint flags);
            [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after,
                int x, int y, int width, int height, uint flags);
        }
    }
}
