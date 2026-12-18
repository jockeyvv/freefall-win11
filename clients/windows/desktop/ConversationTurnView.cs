using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Freefall.Desktop
{
    internal sealed class ConversationTurnView : TableLayoutPanel
    {
        private readonly ConversationTurn turn;
        private readonly TextBox prompt;
        private readonly TextBox execution;
        private readonly TextBox reply;
        private readonly TableLayoutPanel userTrack;
        private readonly TableLayoutPanel assistant;
        private readonly ConversationBubble replyBubble;
        private readonly Label outcome;
        private readonly Button executionToggle;
        private bool expanded;
        private bool userToggled;
        private int availableWidth;

        internal ConversationTurnView(ConversationTurn turn)
        {
            this.turn = turn;
            ColumnCount = 1;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = Color.White;
            Margin = new Padding(3, 10, 3, 20);

            userTrack = Group(Color.White, Padding.Empty);
            userTrack.Padding = Padding.Empty;
            var userColor = Color.FromArgb(214, 234, 255);
            var userBubble = new ConversationBubble(userColor);
            var user = Group(userColor, Padding.Empty);
            user.Padding = Padding.Empty;
            user.Controls.Add(Heading("你"));
            prompt = MessageBox(userColor, "用户消息", turn.Prompt);
            user.Controls.Add(prompt);
            userBubble.Controls.Add(user);
            userTrack.Controls.Add(userBubble);
            if (turn.CreatedUtc != default(DateTime))
            {
                var timestamp = new Label { Text = turn.CreatedUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm"),
                    Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleRight,
                    Font = new Font("Segoe UI", 8.5f), ForeColor = DesktopTheme.Muted, BackColor = Color.White, Margin = Padding.Empty };
                userTrack.Controls.Add(timestamp);
            }
            Controls.Add(userTrack);

            assistant = Group(Color.White, Padding.Empty);
            assistant.Padding = new Padding(10, 4, 10, 4);
            var header = new TableLayoutPanel { ColumnCount = 3, RowCount = 1, AutoSize = true, Dock = DockStyle.Top,
                BackColor = Color.White, Margin = Padding.Empty };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.Controls.Add(new AgentMark { Size = new Size(29, 29), Anchor = AnchorStyles.Left, Margin = Padding.Empty }, 0, 0);
            header.Controls.Add(Heading("Freefall"), 1, 0);
            outcome = Heading(string.Empty);
            outcome.Font = new Font("Microsoft YaHei UI", 9f);
            outcome.ForeColor = DesktopTheme.Muted;
            outcome.TextAlign = ContentAlignment.MiddleRight;
            header.Controls.Add(outcome, 2, 0);
            assistant.Controls.Add(header);

            expanded = turn.State == "running";
            executionToggle = MainForm.ButtonWith(string.Empty, Color.FromArgb(243, 247, 252));
            executionToggle.Dock = DockStyle.Top;
            executionToggle.TextAlign = ContentAlignment.MiddleLeft;
            executionToggle.Height = 32;
            executionToggle.MinimumSize = new Size(0, 32);
            executionToggle.AutoSize = false;
            executionToggle.Margin = new Padding(0, 4, 0, 4);
            executionToggle.AccessibleName = "执行过程";
            executionToggle.Click += (sender, args) =>
            {
                userToggled = true;
                expanded = !expanded;
                RefreshTurn();
            };
            assistant.Controls.Add(executionToggle);
            execution = MessageBox(Color.FromArgb(248, 251, 255), "执行过程日志", turn.ExecutionLog);
            execution.Font = new Font("Microsoft YaHei UI", 9f);
            assistant.Controls.Add(execution);

            var replyColor = Color.FromArgb(237, 245, 255);
            replyBubble = new ConversationBubble(replyColor) { Margin = new Padding(0, 8, 0, 0) };
            var replyGroup = Group(replyColor, Padding.Empty);
            replyGroup.Padding = Padding.Empty;
            replyGroup.Controls.Add(Heading("模型回复"));
            reply = MessageBox(replyColor, "模型回复内容", turn.Reply);
            replyGroup.Controls.Add(reply);
            replyBubble.Controls.Add(replyGroup);
            assistant.Controls.Add(replyBubble);
            Controls.Add(assistant);
            RefreshTurn();
        }

        private static TableLayoutPanel Group(Color background, Padding margin)
        {
            var group = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = background, Margin = margin, Padding = new Padding(14, 10, 14, 10), Dock = DockStyle.Top };
            group.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return group;
        }

        private static Label Heading(string text)
        {
            return new Label { Text = text, AutoSize = true, ForeColor = DesktopTheme.Ink, BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 5), Anchor = AnchorStyles.Left };
        }

        private static TextBox MessageBox(Color color, string accessibleName, string text)
        {
            return new TextBox { Text = text ?? string.Empty, AccessibleName = accessibleName, Multiline = true, ReadOnly = true,
                BorderStyle = BorderStyle.None, BackColor = color, ForeColor = DesktopTheme.Ink, WordWrap = true,
                ScrollBars = ScrollBars.None, Dock = DockStyle.Top, Margin = Padding.Empty,
                Font = new Font("Microsoft YaHei UI", 10.5f), TabStop = true };
        }

        internal static string StatusText(string state)
        {
            switch (state)
            {
                case "running": return "执行中";
                case "done": return "已完成";
                case "needs_input": return "等待回复";
                case "stopped": return "已停止";
                case "failed": return "执行失败";
                default: return "未完成";
            }
        }

        internal void SetWidth(int width)
        {
            availableWidth = Math.Max(180, width);
            MinimumSize = new Size(availableWidth, 0);
            MaximumSize = new Size(availableWidth, 0);
            Width = availableWidth;
            userTrack.Margin = new Padding(Math.Max(24, availableWidth / 5), 0, 5, 12);
            assistant.Margin = new Padding(0, 0, Math.Max(20, availableWidth / 8), 0);
            ResizeMessages();
        }

        internal void RefreshTurn()
        {
            var running = turn.State == "running";
            if (!running && !userToggled) expanded = turn.State == "failed" || turn.State == "interrupted";
            outcome.Text = StatusText(turn.State);
            outcome.ForeColor = turn.State == "failed" ? DesktopTheme.Danger : running ? DesktopTheme.Blue : DesktopTheme.Muted;
            executionToggle.Text = (expanded ? "▾  执行过程" : "▸  执行过程") + (turn.Steps > 0 ? "  ·  " + turn.Steps + " 条记录" : string.Empty);
            if (execution.Text != turn.ExecutionLog) execution.Text = turn.ExecutionLog ?? string.Empty;
            execution.Visible = expanded && execution.TextLength != 0;
            if (reply.Text != turn.Reply) reply.Text = turn.Reply ?? string.Empty;
            replyBubble.Visible = reply.TextLength != 0;
            ResizeMessages();
        }

        private void ResizeMessages()
        {
            if (availableWidth == 0) return;
            ResizeMessage(prompt, availableWidth - userTrack.Margin.Horizontal - 34, 240);
            ResizeMessage(execution, availableWidth - assistant.Margin.Horizontal - 24, 155);
            ResizeMessage(reply, availableWidth - assistant.Margin.Horizontal - 54, 420);
        }

        private static void ResizeMessage(TextBox box, int width, int maxHeight)
        {
            using (var graphics = box.CreateGraphics())
            {
                var size = TextRenderer.MeasureText(graphics, string.IsNullOrEmpty(box.Text) ? " " : box.Text, box.Font,
                    new Size(Math.Max(100, width - 6), 32767),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                var bars = size.Height + 12 > maxHeight ? ScrollBars.Vertical : ScrollBars.None;
                if (box.ScrollBars != bars) box.ScrollBars = bars;
                box.Height = Math.Max(box.Font.Height + 7, Math.Min(maxHeight, size.Height + 12));
            }
        }
    }

    internal sealed class ConversationBubble : Panel
    {
        private readonly Color fill;

        internal ConversationBubble(Color fill)
        {
            this.fill = fill;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Dock = DockStyle.Top;
            Padding = new Padding(14, 11, 14, 11);
            Margin = Padding.Empty;
            BackColor = Color.White;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            if (Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = DesktopTheme.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), 13))
            using (var brush = new SolidBrush(fill)) e.Graphics.FillPath(brush, shape);
        }
    }
}
