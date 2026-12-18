using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Freefall.Desktop
{
    internal static class DesktopTheme
    {
        internal static readonly Color Ink = Color.FromArgb(25, 47, 79);
        internal static readonly Color Muted = Color.FromArgb(91, 113, 144);
        internal static readonly Color Blue = Color.FromArgb(47, 108, 229);
        internal static readonly Color SoftBlue = Color.FromArgb(230, 239, 253);
        internal static readonly Color Border = Color.FromArgb(218, 229, 247);
        internal static readonly Color Danger = Color.FromArgb(181, 51, 70);

        internal static GraphicsPath Rounded(RectangleF rectangle, float radius)
        {
            var path = new GraphicsPath();
            var diameter = Math.Min(radius * 2, Math.Min(rectangle.Width, rectangle.Height));
            if (diameter <= 0) return path;
            path.AddArc(rectangle.X, rectangle.Y, diameter, diameter, 180, 90);
            path.AddArc(rectangle.Right - diameter, rectangle.Y, diameter, diameter, 270, 90);
            path.AddArc(rectangle.Right - diameter, rectangle.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rectangle.X, rectangle.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    // Native WinForms controls remain in charge of focus, keyboard activation
    // and accessibility. Drawing is limited to the presentation of the buttons.
    internal sealed class AccentButton : Button
    {
        private bool hovered;
        private bool pressed;
        internal Color FillColor { get; set; }

        internal AccentButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor, true);
            SetStyle(ControlStyles.Opaque, false);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Repaint the exact parent surface through the entire button
            // buffer, including corners outside the rounded fill.
            if (Parent != null && Parent.BackColor.A == 255)
                e.Graphics.Clear(Parent.BackColor);
            else
                base.OnPaintBackground(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            OnPaintBackground(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var fill = !Enabled ? Color.FromArgb(234, 239, 247) : FillColor;
            if (Enabled && pressed) fill = ControlPaint.Dark(fill, 0.08f);
            else if (Enabled && hovered) fill = ControlPaint.Light(fill, 0.12f);
            using (var shape = DesktopTheme.Rounded(new RectangleF(1.5f, 1.5f, Width - 3, Height - 3), 9))
            using (var brush = new SolidBrush(fill))
            {
                e.Graphics.FillPath(brush, shape);
                if (fill.GetBrightness() > .75f)
                {
                    using (var edge = new Pen(Enabled ? DesktopTheme.Border : Color.FromArgb(226, 233, 244)))
                        e.Graphics.DrawPath(edge, shape);
                }
                if (Focused && ShowFocusCues)
                {
                    using (var outline = new Pen(DesktopTheme.Blue, 2))
                        e.Graphics.DrawPath(outline, shape);
                }
            }
            var leftAligned = TextAlign == ContentAlignment.MiddleLeft;
            var textBounds = leftAligned ? Rectangle.Inflate(ClientRectangle, -10, 0) : ClientRectangle;
            TextRenderer.DrawText(e.Graphics, Text, Font, textBounds,
                Enabled ? ForeColor : Color.FromArgb(122, 139, 165),
                (leftAligned ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter) | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    internal sealed class WorkspaceBackdrop : Panel
    {
        internal WorkspaceBackdrop()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var gradient = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(249, 252, 255), Color.FromArgb(222, 235, 253), 32f))
                g.FillRectangle(gradient, ClientRectangle);

            // Low-contrast orbital lines lend the workspace depth without
            // competing with the task and log cards.
            var scale = Math.Min(Width / 1050f, Height / 720f);
            var ring = 410 * scale;
            using (var brush = new LinearGradientBrush(new RectangleF(Width - ring, -ring / 3, ring, ring),
                Color.FromArgb(28, 172, 206, 255), Color.FromArgb(60, 105, 161, 246), 90f))
                g.FillEllipse(brush, Width - ring, -ring / 3, ring, ring);
            using (var pen = new Pen(Color.FromArgb(66, 147, 184, 240), Math.Max(1, scale)))
            {
                for (var i = 0; i < 9; i++)
                {
                    var offset = i * 13 * scale;
                    g.DrawBezier(pen, Width * 0.50f, -54 + offset,
                        Width * 0.72f, 4 + offset, Width * 0.73f, 240 * scale + offset,
                        Width + 36, 84 * scale + offset);
                }
            }
            var lower = new RectangleF(-238 * scale, Height - 255 * scale, 490 * scale, 490 * scale);
            using (var pen = new Pen(Color.FromArgb(56, 114, 175, 244), 47 * scale))
                g.DrawArc(pen, lower, 215, 116);
            using (var pen = new Pen(Color.FromArgb(88, 255, 255, 255), 2 * scale))
                g.DrawEllipse(pen, lower);
        }
    }

    internal sealed class WorkspaceCard : Panel
    {
        internal WorkspaceCard()
        {
            BackColor = Color.Transparent;
            DoubleBuffered = true;
            ResizeRedraw = true;
            Padding = new Padding(20, 15, 20, 18);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            if (Width < 8 || Height < 8) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shadow = DesktopTheme.Rounded(new RectangleF(2, 5, Width - 4, Height - 6), 17))
            using (var shadowBrush = new SolidBrush(Color.FromArgb(16, 37, 86, 161)))
                g.FillPath(shadowBrush, shadow);
            using (var outline = DesktopTheme.Rounded(new RectangleF(1, 1, Width - 3, Height - 5), 16))
            using (var brush = new SolidBrush(Color.White))
            using (var pen = new Pen(DesktopTheme.Border))
            {
                g.FillPath(brush, outline);
                g.DrawPath(pen, outline);
            }
        }
    }

    internal sealed class FieldChrome : Panel
    {
        internal FieldChrome(Control input)
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.White;
            Height = 34;
            Padding = new Padding(8, 5, 8, 4);
            input.Dock = DockStyle.Fill;
            var text = input as TextBox;
            if (text != null) text.BorderStyle = BorderStyle.None;
            var numeric = input as NumericUpDown;
            if (numeric != null) numeric.BorderStyle = BorderStyle.None;
            var combo = input as ComboBox;
            if (combo != null) combo.FlatStyle = FlatStyle.Flat;
            Controls.Add(input);
            input.Enter += (sender, args) => Invalidate();
            input.Leave += (sender, args) => Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 5 || Height < 5) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = DesktopTheme.Rounded(new RectangleF(1, 1, Width - 3, Height - 3), 7))
            using (var pen = new Pen(ContainsFocus ? DesktopTheme.Blue : Color.FromArgb(205, 219, 241)))
                e.Graphics.DrawPath(pen, shape);
        }
    }

    internal sealed class AgentMark : Control
    {
        internal AgentMark()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Size = new Size(54, 54);
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = DesktopTheme.Rounded(new RectangleF(2, 2, Width - 4, Height - 4), Width * .28f))
            using (var gradient = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(83, 160, 255), DesktopTheme.Blue, 48f))
                g.FillPath(gradient, shape);
            // An original cursor and two orbiting strokes represent desktop input.
            var unit = Width / 54f;
            var save = g.Save();
            g.ScaleTransform(unit, unit);
            using (var white = new SolidBrush(Color.White))
                g.FillPolygon(white, new[] { new PointF(17, 13), new PointF(38, 28),
                    new PointF(28, 30), new PointF(25, 40), new PointF(23, 31), new PointF(17, 35) });
            using (var pen = new Pen(Color.FromArgb(178, 255, 255, 255), 1.8f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                g.DrawArc(pen, 10, 8, 34, 35, 204, 76);
                g.DrawArc(pen, 10, 8, 34, 35, 24, 58);
            }
            g.Restore(save);
        }
    }
}
