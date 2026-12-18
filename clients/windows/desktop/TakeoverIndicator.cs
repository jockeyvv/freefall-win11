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
    // The indicator is a desktop decoration. It must never get focus, accept
    // mouse input, enter the capture stream, or change the user's cursor scheme.
    internal sealed class TakeoverIndicator : IDisposable
    {
        internal const string WindowTitle = "Freefall Agent 正在操作电脑";
        private readonly List<IndicatorWindow> edges = new List<IndicatorWindow>();
        private readonly Timer timer = new Timer { Interval = 25 };
        private IndicatorWindow pointer;
        private Rectangle[] displays = new Rectangle[0];
        private int elapsedTicks;
        private Point lastPointer;

        internal TakeoverIndicator()
        {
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
                catch (Win32Exception) { Hide(); }
            };
        }

        internal bool Show()
        {
            if (timer.Enabled) return true;
            try
            {
                displays = DisplayBounds();
                foreach (var bounds in displays)
                {
                    var edge = new IndicatorWindow(WindowTitle, bounds);
                    edges.Add(edge);
                    using (var artwork = DrawScreen(bounds.Size, edge.Scale)) edge.Present(artwork);
                }
                lastPointer = Cursor.Position;
                var pointerBounds = new Rectangle(lastPointer.X - 24, lastPointer.Y - 24, 64, 64);
                pointer = new IndicatorWindow("Freefall Agent 光标", pointerBounds);
                using (var artwork = DrawPointer()) pointer.Present(artwork);
                elapsedTicks = 0;
                timer.Start();
                return true;
            }
            catch (Win32Exception)
            {
                Hide();
                return false;
            }
        }

        internal void Hide()
        {
            timer.Stop();
            if (pointer != null) { pointer.Dispose(); pointer = null; }
            foreach (var edge in edges) edge.Dispose();
            edges.Clear();
        }

        public void Dispose() { Hide(); timer.Dispose(); }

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

        private static Bitmap DrawScreen(Size size, float scale)
        {
            var image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var glow = Math.Max(16, (int)(32 * scale));
                for (var i = glow - 1; i >= 0; i--)
                {
                    var strength = 1f - (float)i / glow;
                    var alpha = (int)(150 * strength * strength);
                    var bounds = new RectangleF(i + .5f, i + .5f, size.Width - 2 * i - 1, size.Height - 2 * i - 1);
                    using (var gradient = new LinearGradientBrush(bounds, Color.FromArgb(alpha, 39, 162, 255),
                        Color.FromArgb(alpha, 114, 90, 242), 35f))
                    using (var pen = new Pen(gradient, 1.2f)) g.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                }

                // Keep the status compact and readable on both light and dark desktops.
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
                    var pill = new RectangleF((size.Width - width) / 2, 13 * scale, width, height);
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
                // Windows 11 removes this entire window from WGC monitor capture.
                // If exclusion is unavailable, don't display a decoration in the agent's frame.
                if (!SetWindowDisplayAffinity(Handle, ExcludeFromCapture))
                {
                    var error = new Win32Exception();
                    DestroyHandle();
                    throw error;
                }
            }

            internal float Scale { get { return Math.Max(1f, GetDpiForWindow(Handle) / 96f); } }

            internal void Present(Bitmap image)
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
            [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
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
