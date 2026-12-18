using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace Freefall.Desktop
{
    internal sealed class PromptDialog : Form
    {
        private readonly Timer tick;
        private readonly Approval approval;
        private readonly Label remaining = MainForm.Caption(string.Empty);
        private readonly Color accent = DesktopTheme.Blue;
        private readonly Color danger = DesktopTheme.Danger;
        internal readonly string Id;
        internal bool Result { get; private set; }
        internal bool ApprovedFromForeground { get; private set; }
        internal bool Withdrawn { get; private set; }
        internal event Action StopRequested;

        internal PromptDialog(string id, string title, string message, double? seconds, bool highRisk)
        {
            Id = id;
            var watch = Stopwatch.StartNew();
            approval = new Approval(seconds, () => watch.Elapsed.TotalSeconds);
            Text = title;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Microsoft YaHei UI", 10.0f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(600, 330);
            MinimumSize = new Size(530, 315);
            StartPosition = FormStartPosition.CenterScreen;
            // Make approvals independently selectable while the main panel is minimized.
            ShowInTaskbar = true;
            TopMost = true;
            MinimizeBox = false;
            MaximizeBox = false;
            BackColor = Color.FromArgb(239, 246, 255);

            var card = new WorkspaceCard { Dock = DockStyle.Fill, Padding = new Padding(21, 17, 21, 21), Margin = Padding.Empty };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.White };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var heading = MainForm.Caption(title);
            heading.ForeColor = highRisk ? danger : accent;
            heading.Font = new Font(Font.FontFamily, 16.0f, FontStyle.Bold);
            heading.Margin = new Padding(0, 0, 0, 13);
            layout.Controls.Add(heading);
            // 模型与 Brain 的确认内容作为纯文本呈现，可滚动和复制，不解析可执行内容。
            var description = MainForm.Input(true);
            description.Text = message;
            description.AccessibleName = "授权详情";
            description.ScrollBars = ScrollBars.Vertical;
            description.ReadOnly = true;
            description.BackColor = Color.FromArgb(247, 250, 255);
            description.BorderStyle = BorderStyle.None;
            description.Margin = new Padding(0, 3, 0, 5);
            layout.Controls.Add(description);
            remaining.Visible = seconds.HasValue;
            remaining.Margin = new Padding(0, 4, 0, 4);
            layout.Controls.Add(remaining);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(0, 9, 0, 0) };
            var deny = MainForm.ButtonWith("拒绝", DesktopTheme.SoftBlue);
            var allow = MainForm.ButtonWith("允许", accent);
            var stop = MainForm.ButtonWith("紧急停止", danger);
            deny.Click += (sender, args) => Close();
            allow.Click += (sender, args) =>
            {
                Result = approval.Complete(true);
                ApprovedFromForeground = Result && ForegroundWindow.Current == Handle;
                Close();
            };
            stop.Click += (sender, args) => { var request = StopRequested; if (request != null) request(); };
            buttons.Controls.AddRange(new Control[] { deny, allow, stop });
            layout.Controls.Add(buttons);
            card.Controls.Add(layout);
            Controls.Add(card);
            AcceptButton = deny;
            CancelButton = deny;
            ActiveControl = deny;

            tick = new Timer { Interval = 100, Enabled = seconds.HasValue };
            tick.Tick += (sender, args) => UpdateCountdown();
            Shown += (sender, args) => UpdateCountdown();
        }

        internal void Withdraw()
        {
            Withdrawn = true;
            Result = false;
            Close();
        }

        private void UpdateCountdown()
        {
            var seconds = approval.Remaining;
            if (!seconds.HasValue) return;
            if (seconds.Value <= 0) { Close(); return; }
            remaining.Text = "剩余 " + Math.Ceiling(seconds.Value) + " 秒，超时自动拒绝。";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && tick != null) tick.Dispose();
            base.Dispose(disposing);
        }
    }
}
