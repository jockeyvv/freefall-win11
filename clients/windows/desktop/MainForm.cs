using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Freefall.Desktop
{
    internal sealed class MainForm : Form
    {
        private static readonly Color Ink = DesktopTheme.Ink;
        private static readonly Color Secondary = DesktopTheme.SoftBlue;
        private static readonly Color Accent = DesktopTheme.Blue;
        private static readonly Color Danger = DesktopTheme.Danger;
        private static readonly Color Surface = Color.FromArgb(240, 247, 255);
        private const string HomeExample = "例如：打开计算器，计算 17 × 23 并核对结果。";

        private readonly TextBox task = Input(true);
        private readonly TextBox target = Input(false);
        private readonly TextBox model = Input(false);
        private readonly TextBox apiKey = Input(false);
        private readonly TextBox endpoint = Input(false);
        private readonly NumericUpDown taskMinutes = new NumericUpDown { Minimum = 1, Maximum = 60, Value = 10, Dock = DockStyle.Fill };
        private readonly Button forgetKey = ButtonWith("清除密钥缓存", Secondary);
        private readonly Button saveConnection = ButtonWith("保存连接", Accent);
        private readonly Label connectionStatus = Caption("连接信息可加密保存到本机。");
        private readonly CredentialCache credentialCache;
        private ConnectionSettings savedConnections = new ConnectionSettings();
        private readonly Dictionary<string, CachedCredential> connectionDrafts = new Dictionary<string, CachedCredential>(StringComparer.Ordinal);
        private Provider displayedProvider;
        private bool restoringCredential;
        private readonly ComboBox provider = Selection();
        private readonly ComboBox mode = Selection();
        private readonly CheckBox taskAuto = new CheckBox { Text = "一次授权，全自动执行", Checked = true, AutoSize = true };
        private readonly Button start = ButtonWith("开始任务", Accent);
        private readonly Button check = ButtonWith("测试图片识别连接", Secondary);
        private bool checking;
        private readonly Button pause = ButtonWith("暂停", Secondary);
        private readonly Button stop = ButtonWith("紧急停止", Danger);
        private readonly Label status = Caption("就绪");
        private readonly Label conversationTitle = SectionTitle("新会话");
        private readonly Label providerSummary = Caption(string.Empty);
        private readonly Button settingsToggle = ButtonWith("模型设置", Secondary);
        private readonly Button sidebarToggle = ButtonWith("收起列表", Secondary);
        private readonly Button logo = new Button { Text = "Freefall", AutoSize = true, FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent, ForeColor = Ink, AccessibleName = "Freefall 返回首页", Cursor = Cursors.Hand };
        private readonly Button newConversation = ButtonWith("＋ 新会话", Accent);
        private readonly ListBox conversationList = new ListBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, BackColor = Color.White };
        private readonly FlowLayoutPanel timeline = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.White, Padding = new Padding(2), Margin = Padding.Empty };
        private readonly ConversationStore conversationStore;
        private readonly TakeoverIndicator takeoverIndicator = new TakeoverIndicator();
        private readonly List<Conversation> conversations = new List<Conversation>();
        private Conversation selectedConversation;
        private ConversationTurn activeTurn;
        private ConversationTurnView activeView;
        private Control homeHero;
        private Control activityPane;
        private Label composerExample;
        private TableLayoutPanel pageLayout;
        private TableLayoutPanel composerLayout;
        private Control sidebarPane;
        private bool sidebarVisible = true;
        private bool homeMode = true;
        private bool updatingConversationList;
        private bool historySaveFailed;
        private TableLayoutPanel workspaceColumns;
        private Control settingsPane;
        private Panel workArea;
        private Control workspaceContent;
        private bool settingsVisible;
        private readonly string executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "freefall-windows.exe");
        private readonly List<string> secrets = new List<string>();
        private DesktopProcess process;
        private PromptDialog pending;
        private bool paused;
        private bool pauseRequested;
        private bool taskRunning;
        private bool stopping;
        private bool closing;
        private bool indicatorWarningShown;
        private string terminalState;
        private string lastError;

        internal MainForm() : this(CredentialCache.ForCurrentUser(), ConversationStore.ForCurrentUser()) { }

        internal MainForm(CredentialCache cache, ConversationStore store)
        {
            credentialCache = cache;
            conversationStore = store;
            Text = "Freefall 桌面操作";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Microsoft YaHei UI", 10.0f);
            BackColor = Surface;
            ForeColor = Ink;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1230, 790);
            MinimumSize = new Size(920, 690);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;

            mode.Items.AddRange(new object[] { "预演（Dry-run）", "实际操作（Drive）" });
            mode.SelectedIndex = 0;
            provider.Items.AddRange(new object[]
            {
                new Provider("沿用 Freefall 配置", null, null, null), new Provider("OpenAI", "openai", "OPENAI_API_KEY", "https://api.openai.com/v1"),
                new Provider("Anthropic", "anthropic", "ANTHROPIC_API_KEY", "https://api.anthropic.com/v1"), new Provider("Gemini", "gemini", "GEMINI_API_KEY", "https://generativelanguage.googleapis.com/v1beta"),
                new Provider("OpenRouter", "openrouter", "OPENROUTER_API_KEY", "https://openrouter.ai/api/v1"), new Provider("DeepSeek", "deepseek", "DEEPSEEK_API_KEY", "https://api.deepseek.com"),
                new Provider("OpenAI 兼容服务", "openai-compatible", "OPENAI_COMPATIBLE_API_KEY", "http://localhost:8000/v1"),
                new Provider("Ollama", "ollama", "OLLAMA_API_KEY", "http://localhost:11434/v1"), new Provider("LM Studio", "lmstudio", "LMSTUDIO_API_KEY", "http://localhost:1234/v1"),
                new Provider("vLLM", "vllm", "VLLM_API_KEY", "http://localhost:8000/v1"), new Provider("Vercel AI Gateway", "vercel", "AI_GATEWAY_API_KEY", "https://ai-gateway.vercel.sh/v1")
            });
            provider.SelectedIndex = 0;
            apiKey.UseSystemPasswordChar = true;
            apiKey.AccessibleName = "API 密钥";
            task.AccessibleName = "任务指令";
            task.BorderStyle = BorderStyle.None;
            task.BackColor = Color.White;
            task.Font = new Font(Font.FontFamily, 12f);
            status.AutoEllipsis = true;
            status.Dock = DockStyle.Fill;

            SuspendLayout();
            Controls.Add(BuildLayout());
            ResumeLayout();
            provider.SelectedIndexChanged += (sender, args) =>
            {
                if (restoringCredential) return;
                RememberDraft();
                DisplayConnection((Provider)provider.SelectedItem);
                UpdateControls();
            };
            model.TextChanged += (sender, args) => { UpdateProviderSummary(); ConnectionEdited(); };
            mode.SelectedIndexChanged += (sender, args) => UpdateControls();
            endpoint.TextChanged += (sender, args) =>
            {
                if (restoringCredential) return;
                ConnectionEdited();
                UpdateControls();
            };
            apiKey.TextChanged += (sender, args) =>
            {
                if (restoringCredential) return;
                ConnectionEdited();
            };
            saveConnection.Click += (sender, args) => SaveConnection();
            forgetKey.Click += (sender, args) => ClearCachedCredential();
            check.Click += (sender, args) => CheckVision();
            start.Click += (sender, args) => StartTask();
            pause.Click += (sender, args) =>
            {
                if (process == null || stopping || pauseRequested) return;
                // 恢复时先退出工作区，执行器只在拿到真实任务窗口的新截图后继续。
                if (paused)
                {
                    WindowState = FormWindowState.Minimized;
                    process.Send(DesktopProtocol.Encode("resume"));
                }
                else PauseTask();
            };
            stop.Click += (sender, args) => StopTask();
            settingsToggle.Click += (sender, args) => SetSettingsVisible(!settingsVisible);
            sidebarToggle.Click += (sender, args) =>
            {
                if (homeMode)
                {
                    var recent = conversations.OrderByDescending(c => c.UpdatedUtc).FirstOrDefault();
                    if (recent != null) SelectConversation(recent);
                }
                else SetSidebarVisible(!sidebarVisible);
            };
            logo.Click += (sender, args) => NewConversation();
            newConversation.Click += (sender, args) => NewConversation();
            conversationList.SelectedIndexChanged += (sender, args) =>
            {
                if (!updatingConversationList && conversationList.SelectedItem is Conversation)
                    SelectConversation((Conversation)conversationList.SelectedItem);
            };
            task.KeyDown += (sender, args) =>
            {
                if (args.Control && args.KeyCode == Keys.Enter && start.Enabled)
                {
                    args.SuppressKeyPress = true;
                    StartTask();
                }
            };
            Resize += (sender, args) => PauseWhenPanelIsVisible();
            FormClosing += OnClosing;
            FormClosed += (sender, args) => takeoverIndicator.Dispose();
            try { conversations.AddRange(conversationStore.Load()); }
            catch (Exception) { SetStatus("无法读取本地会话历史。"); }
            ShowHome();
            RestoreConnections();
            SetSettingsVisible(((Provider)provider.SelectedItem).Id == null);
            UpdateControls();
        }

        private Control BuildLayout()
        {
            var backdrop = new WorkspaceBackdrop { Dock = DockStyle.Fill };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 14, 22, 10), ColumnCount = 1, RowCount = 3, BackColor = Color.Transparent };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            backdrop.Controls.Add(layout);

            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            logo.Font = new Font("Segoe UI", 19, FontStyle.Bold);
            logo.FlatAppearance.BorderSize = 0;
            logo.FlatAppearance.MouseOverBackColor = Secondary;
            logo.FlatAppearance.MouseDownBackColor = Color.FromArgb(211, 228, 250);
            logo.UseVisualStyleBackColor = false;
            logo.Anchor = AnchorStyles.Left;
            logo.Margin = new Padding(0, 0, 12, 0);
            providerSummary.AutoSize = false;
            providerSummary.AutoEllipsis = true;
            providerSummary.Dock = DockStyle.Fill;
            providerSummary.TextAlign = ContentAlignment.MiddleRight;
            providerSummary.Margin = new Padding(16, 0, 14, 0);
            settingsToggle.Anchor = AnchorStyles.Right;
            settingsToggle.Margin = Padding.Empty;
            sidebarToggle.MinimumSize = new Size(108, 34);
            sidebarToggle.Anchor = AnchorStyles.Left;
            sidebarToggle.Margin = new Padding(0, 0, 16, 0);
            header.Controls.Add(logo, 0, 0);
            header.Controls.Add(sidebarToggle, 1, 0);
            header.Controls.Add(providerSummary, 2, 0);
            header.Controls.Add(settingsToggle, 3, 0);
            layout.Controls.Add(header, 0, 0);

            workspaceColumns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            workspaceColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ScaleWidth(232)));
            workspaceColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            workspaceColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
            sidebarPane = BuildSidebar();
            workspaceColumns.Controls.Add(sidebarPane, 0, 0);
            workArea = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Color.Transparent };
            workspaceContent = BuildWorkspace();
            workArea.Controls.Add(workspaceContent);
            workArea.Resize += (sender, args) => ReflowWorkspace();
            workspaceColumns.Controls.Add(workArea, 1, 0);
            settingsPane = BuildSettingsPane();
            workspaceColumns.Controls.Add(settingsPane, 2, 0);
            layout.Controls.Add(workspaceColumns, 0, 1);
            workspaceColumns.SizeChanged += (sender, args) =>
            {
                if (!homeMode && settingsVisible && sidebarVisible && workspaceColumns.Width < ScaleWidth(1080)) SetSidebarVisible(false);
            };

            var hint = Caption("Ctrl+Enter 发送  ·  连按两次 Esc 可停止任务  ·  恢复控制面板时自动暂停");
            hint.AutoSize = false;
            hint.Dock = DockStyle.Fill;
            hint.TextAlign = ContentAlignment.MiddleCenter;
            hint.Margin = Padding.Empty;
            layout.Controls.Add(hint, 0, 2);
            return backdrop;
        }

        private Control BuildWorkspace()
        {
            var content = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, Padding = new Padding(0, 3, 0, 2), BackColor = Color.Transparent };
            pageLayout = content;
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 216));
            homeHero = BuildHomeHero();
            content.Controls.Add(homeHero, 0, 0);

            var activity = new WorkspaceCard { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
            var activityLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Color.White, Margin = Padding.Empty };
            activityLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            activityLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = Color.White };
            details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
            details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
            conversationTitle.AutoSize = false;
            conversationTitle.AutoEllipsis = true;
            conversationTitle.Dock = DockStyle.Fill;
            conversationTitle.TextAlign = ContentAlignment.MiddleLeft;
            conversationTitle.AccessibleName = "当前会话标题";
            details.Controls.Add(conversationTitle, 0, 0);
            status.AutoSize = false;
            status.TextAlign = ContentAlignment.MiddleRight;
            status.Margin = new Padding(8, 0, 0, 0);
            details.Controls.Add(status, 1, 0);
            timeline.AccessibleName = "会话消息";
            timeline.SizeChanged += (sender, args) => ResizeTimeline();
            activityLayout.Controls.Add(details, 0, 0);
            activityLayout.Controls.Add(timeline, 0, 1);
            activity.Controls.Add(activityLayout);
            activityPane = activity;
            content.Controls.Add(activity, 0, 1);

            var composer = new WorkspaceCard { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 2) };
            composerLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.White, Margin = Padding.Empty };
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            var title = SectionTitle("任务指令");
            composerExample = Caption(HomeExample);
            composerExample.AutoEllipsis = true;
            composerExample.AutoSize = false;
            composerExample.Dock = DockStyle.Fill;
            composerExample.Margin = Padding.Empty;
            task.Margin = new Padding(0, 5, 0, 8);
            task.ScrollBars = ScrollBars.Vertical;
            var taskHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = Color.White };
            taskHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            taskHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            taskAuto.ForeColor = DesktopTheme.Muted;
            taskAuto.Margin = Padding.Empty;
            taskAuto.Anchor = AnchorStyles.Right;
            taskHeader.Controls.Add(title, 0, 0);
            taskHeader.Controls.Add(taskAuto, 1, 0);
            composerLayout.Controls.Add(taskHeader, 0, 0);
            composerLayout.Controls.Add(composerExample, 0, 1);
            composerLayout.Controls.Add(task, 0, 2);

            var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = Padding.Empty, BackColor = Color.White };
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 175));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            mode.AccessibleName = "操作模式";
            var modeField = new FieldChrome(mode) { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
            pause.MinimumSize = new Size(68, 35);
            stop.MinimumSize = new Size(92, 35);
            start.MinimumSize = new Size(112, 35);
            pause.Anchor = stop.Anchor = start.Anchor = AnchorStyles.Right;
            start.Margin = Padding.Empty;
            actions.Controls.Add(modeField, 0, 0);
            actions.Controls.Add(pause, 2, 0);
            actions.Controls.Add(stop, 3, 0);
            actions.Controls.Add(start, 4, 0);
            composerLayout.Controls.Add(actions, 0, 3);
            composer.Controls.Add(composerLayout);
            content.Controls.Add(composer, 0, 2);

            return content;
        }

        private void ReflowWorkspace()
        {
            if (workArea == null || workspaceContent == null) return;
            var width = Math.Max(0, Math.Min(workArea.ClientSize.Width - 12, ScaleWidth(860)));
            var height = homeMode ? Math.Min(workArea.ClientSize.Height, ScaleWidth(398)) : workArea.ClientSize.Height;
            var top = homeMode ? Math.Max(0, (workArea.ClientSize.Height - height) / 2 - ScaleWidth(14)) : 0;
            workspaceContent.Bounds = new Rectangle((workArea.ClientSize.Width - width) / 2, top, width, height);
        }

        private Control BuildSidebar()
        {
            var sidebar = new WorkspaceCard { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 10, 2), Padding = new Padding(13, 15, 13, 14) };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.White, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(SectionTitle("任务会话"), 0, 0);
            newConversation.Dock = DockStyle.Fill;
            newConversation.Margin = new Padding(0, 0, 0, 8);
            layout.Controls.Add(newConversation, 0, 1);
            conversationList.AccessibleName = "任务会话列表";
            conversationList.ItemHeight = ScaleWidth(59);
            conversationList.DrawItem += DrawConversation;
            layout.Controls.Add(conversationList, 0, 2);
            sidebar.Controls.Add(layout);
            return sidebar;
        }

        private void DrawConversation(object sender, DrawItemEventArgs args)
        {
            if (args.Index < 0 || args.Index >= conversationList.Items.Count) return;
            var conversation = (Conversation)conversationList.Items[args.Index];
            var selected = (args.State & DrawItemState.Selected) != 0;
            var rectangle = Rectangle.Inflate(args.Bounds, -3, -3);
            if (rectangle.Width <= 0 || rectangle.Height <= 0) return;
            using (var brush = new SolidBrush(selected ? Secondary : Color.White))
            using (var shape = DesktopTheme.Rounded(rectangle, 9))
                args.Graphics.FillPath(brush, shape);
            var title = new Rectangle(rectangle.X + 10, rectangle.Y + 5, rectangle.Width - 20, rectangle.Height / 2);
            TextRenderer.DrawText(args.Graphics, conversation.Title ?? "新会话", Font, title, selected ? Accent : Ink,
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
            var detail = conversation.Turns.Count == 0 ? "待发送" : conversation.UpdatedUtc.ToLocalTime().ToString("MM-dd HH:mm")
                + "  ·  " + conversation.Turns.Count + " 轮";
            using (var small = new Font(Font.FontFamily, 8.5f))
                TextRenderer.DrawText(args.Graphics, detail, small,
                    new Rectangle(title.X, title.Bottom, title.Width, rectangle.Height - title.Height - 5), DesktopTheme.Muted,
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if ((args.State & DrawItemState.Focus) != 0) args.DrawFocusRectangle();
        }

        private void SetSidebarVisible(bool visible)
        {
            if (visible && settingsVisible && workspaceColumns.Width < ScaleWidth(1080)) SetSettingsVisible(false);
            sidebarVisible = visible;
            ApplyPage();
        }

        private void ApplyPage()
        {
            workspaceColumns.SuspendLayout();
            pageLayout.SuspendLayout();
            try
            {
                if (!homeMode && settingsVisible && workspaceColumns.Width < ScaleWidth(1080)) sidebarVisible = false;
                sidebarPane.Visible = !homeMode && sidebarVisible;
                workspaceColumns.ColumnStyles[0].Width = sidebarPane.Visible ? ScaleWidth(232) : 0;
                sidebarToggle.Text = homeMode || !sidebarVisible ? "任务列表" : "收起列表";
                homeHero.Visible = homeMode;
                activityPane.Visible = !homeMode;
                composerExample.Visible = homeMode;
                pageLayout.RowStyles[0].Height = homeMode ? ScaleWidth(170) : 0;
                pageLayout.RowStyles[1].SizeType = homeMode ? SizeType.Absolute : SizeType.Percent;
                pageLayout.RowStyles[1].Height = homeMode ? 0 : 100;
                pageLayout.RowStyles[2].Height = ScaleWidth(homeMode ? 216 : 180);
                composerLayout.RowStyles[1].Height = homeMode ? ScaleWidth(24) : 0;
            }
            finally { pageLayout.ResumeLayout(true); workspaceColumns.ResumeLayout(true); }
            ReflowWorkspace();
        }

        private void UpdateConversationList()
        {
            updatingConversationList = true;
            conversationList.BeginUpdate();
            try
            {
                conversationList.Items.Clear();
                foreach (var conversation in conversations.OrderByDescending(c => c.UpdatedUtc))
                    conversationList.Items.Add(conversation);
                conversationList.SelectedItem = selectedConversation;
            }
            finally { conversationList.EndUpdate(); updatingConversationList = false; }
        }

        private void NewConversation()
        {
            if (process != null || checking) return;
            ShowHome();
            task.Focus();
        }

        private void ShowHome()
        {
            if (selectedConversation != null && !homeMode) selectedConversation.Draft = task.Text;
            homeMode = true;
            selectedConversation = Conversation.Create();
            task.Clear();
            SetStatus("就绪");
            ApplyPage();
            UpdateConversationList();
            RenderConversation();
            UpdateControls();
        }

        private void SelectConversation(Conversation conversation)
        {
            if (process != null) return;
            if (selectedConversation != null) selectedConversation.Draft = task.Text;
            homeMode = false;
            selectedConversation = conversation;
            task.Text = conversation.Draft;
            conversationTitle.Text = conversation.Title;
            SetStatus(conversation.Turns.Count == 0 ? "就绪" : ConversationTurnView.StatusText(conversation.Turns.Last().State));
            ApplyPage();
            UpdateConversationList();
            RenderConversation();
            UpdateControls();
        }

        private void RenderConversation()
        {
            timeline.SuspendLayout();
            try
            {
                foreach (Control child in timeline.Controls.Cast<Control>().ToArray()) child.Dispose();
                timeline.Controls.Clear();
                activeView = null;
                foreach (var turn in selectedConversation.Turns)
                {
                    var view = new ConversationTurnView(turn);
                    timeline.Controls.Add(view);
                    if (turn == activeTurn) activeView = view;
                }
                ResizeTimeline();
            }
            finally { timeline.ResumeLayout(true); }
            ScrollConversationToEnd();
        }

        private Control BuildHomeHero()
        {
            var hero = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.Transparent, Margin = Padding.Empty };
            hero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            hero.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
            hero.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            hero.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            hero.Controls.Add(new AgentMark { Anchor = AnchorStyles.None, Margin = Padding.Empty }, 0, 0);
            hero.Controls.Add(new Label { Text = "桌面操作 Agent", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter, Font = new Font(Font.FontFamily, 26f, FontStyle.Bold), ForeColor = Ink,
                BackColor = Color.Transparent }, 0, 1);
            hero.Controls.Add(new Label { Text = "描述你的任务，Freefall 会观察屏幕并操作 Windows 应用。",
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopCenter, ForeColor = DesktopTheme.Muted,
                BackColor = Color.Transparent }, 0, 2);
            return hero;
        }

        private void ResizeTimeline()
        {
            var width = Math.Max(180, timeline.ClientSize.Width - timeline.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 6);
            foreach (var view in timeline.Controls.OfType<ConversationTurnView>()) view.SetWidth(width);
        }

        private void ScrollConversationToEnd()
        {
            if (timeline.Controls.Count != 0) timeline.ScrollControlIntoView(timeline.Controls[timeline.Controls.Count - 1]);
        }

        private void SaveConversation()
        {
            if (selectedConversation == null) return;
            try { conversationStore.Save(selectedConversation); historySaveFailed = false; }
            catch (Exception)
            {
                if (historySaveFailed) return;
                historySaveFailed = true;
                if (activeTurn != null) activeTurn.AddLog("本地会话保存失败，本轮内容可能无法在重启后恢复。");
                if (activeView != null) activeView.RefreshTurn();
                SetStatus("本地会话保存失败");
            }
        }

        private Control BuildSettingsPane()
        {
            var card = new WorkspaceCard { Dock = DockStyle.Fill, Margin = new Padding(12, 7, 0, 2), Padding = new Padding(17, 17, 17, 18) };
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White };
            var options = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 10, AutoSize = true, BackColor = Color.White, Margin = Padding.Empty };
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var i = 0; i < 10; i++) options.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var heading = SectionTitle("模型与任务设置");
            heading.Margin = new Padding(0, 1, 0, 16);
            heading.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
            options.Controls.Add(heading, 0, 0);
            options.Controls.Add(Field("模型服务", provider), 0, 1);
            options.Controls.Add(Field("模型 ID", model), 0, 2);
            options.Controls.Add(Field("服务端点（可选）", endpoint), 0, 3);
            options.Controls.Add(Field("API 密钥（可选）", apiKey), 0, 4);
            var connectionActions = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Margin = new Padding(0, 1, 0, 8) };
            connectionActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            connectionActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            saveConnection.Dock = forgetKey.Dock = DockStyle.Fill;
            saveConnection.Margin = new Padding(0, 0, 5, 0);
            forgetKey.Margin = new Padding(5, 0, 0, 0);
            connectionActions.Controls.Add(saveConnection, 0, 0);
            connectionActions.Controls.Add(forgetKey, 1, 0);
            options.Controls.Add(connectionActions, 0, 5);
            check.Dock = DockStyle.Top;
            check.Margin = new Padding(0, 0, 0, 8);
            options.Controls.Add(check, 0, 6);
            connectionStatus.MaximumSize = new Size(280, 0);
            connectionStatus.Margin = new Padding(0, 0, 0, 15);
            options.Controls.Add(connectionStatus, 0, 7);
            options.Controls.Add(Field("限定应用（可选，填写进程名）", target), 0, 8);
            options.Controls.Add(Field("任务时限（分钟）", taskMinutes), 0, 9);
            scroll.Controls.Add(options);
            card.Controls.Add(scroll);
            return card;
        }

        private int ScaleWidth(int width)
        {
            using (var graphics = CreateGraphics()) return (int)Math.Round(width * graphics.DpiX / 96f);
        }

        private void SetSettingsVisible(bool visible)
        {
            if (!homeMode && visible && sidebarVisible && workspaceColumns.Width < ScaleWidth(1080)) SetSidebarVisible(false);
            settingsVisible = visible;
            workspaceColumns.SuspendLayout();
            settingsPane.Visible = visible;
            workspaceColumns.ColumnStyles[2].Width = visible ? ScaleWidth(345) : 0;
            workspaceColumns.ResumeLayout();
            settingsToggle.Text = visible ? "收起设置" : "模型设置";
        }

        private void UpdateProviderSummary()
        {
            var vendor = provider.SelectedItem as Provider;
            if (vendor == null) return;
            providerSummary.Text = vendor.Id == null || string.IsNullOrWhiteSpace(model.Text)
                ? vendor.ToString() : vendor + "  ·  " + model.Text.Trim();
        }

        private static Label SectionTitle(string text)
        {
            return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
                ForeColor = Ink, Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold), Margin = Padding.Empty };
        }

        private static Control Field(string label, Control input)
        {
            var group = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 11), BackColor = Color.White };
            group.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var caption = Caption(label);
            group.Controls.Add(caption, 0, 0);
            group.Controls.Add(new FieldChrome(input) { Dock = DockStyle.Top, Margin = Padding.Empty }, 0, 1);
            input.AccessibleName = label;
            return group;
        }

        internal static Label Caption(string text)
        {
            return new Label { Text = text, AutoSize = true, Margin = new Padding(0, 1, 9, 5), ForeColor = DesktopTheme.Muted, BackColor = Color.Transparent };
        }

        internal static TextBox Input(bool multiple)
        {
            return new TextBox { Dock = DockStyle.Fill, Multiline = multiple, Margin = Padding.Empty, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White };
        }

        private static ComboBox Selection()
        {
            return new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = Padding.Empty };
        }

        internal static Button ButtonWith(string label, Color color)
        {
            return new AccentButton
            {
                Text = label, AutoSize = true, MinimumSize = new Size(100, 36), Padding = new Padding(8, 2, 8, 2),
                FillColor = color, ForeColor = color.GetBrightness() > .75f ? Ink : Color.White, Margin = new Padding(0, 0, 8, 0),
                UseVisualStyleBackColor = false
            };
        }

        private async void CheckVision()
        {
            if (checking || process != null) return;
            var vendor = (Provider)provider.SelectedItem;
            string spec, address;
            if (!ValidateConnection(vendor, out spec, out address)) return;
            var key = ExecutionKey(vendor);
            checking = true;
            UpdateControls();
            ReportConnection("正在测试图片识别连接……");
            try
            {
                var result = await System.Threading.Tasks.Task.Run(() => VisionCheck.Run(spec, vendor.Key, key, address));
                if (!IsDisposed) ReportConnection(result);
            }
            catch (Exception)
            {
                if (!IsDisposed) ReportConnection("无法启动测试，请检查 Brain 安装和 Python 路径。");
            }
            finally
            {
                checking = false;
                if (!IsDisposed) UpdateControls();
            }
        }

        private void StartTask()
        {
            if (process != null || checking || selectedConversation == null) return;
            if (string.IsNullOrWhiteSpace(task.Text)) { SetStatus("请输入任务指令。"); task.Focus(); return; }
            if (!File.Exists(executable)) { SetStatus("未找到同目录的 freefall-windows.exe。"); return; }
            var vendor = (Provider)provider.SelectedItem;
            string overrideId, address;
            if (!ValidateConnection(vendor, out overrideId, out address)) return;

            var drive = mode.SelectedIndex == 1;
            var prompt = task.Text.Trim();
            var request = DesktopProtocol.EncodeTask(prompt, selectedConversation.Context());
            var key = ExecutionKey(vendor);
            secrets.Clear();
            if (key.Length != 0) secrets.Add(key);
            RememberInheritedSecrets();
            paused = pauseRequested = taskRunning = stopping = false;
            indicatorWarningShown = false;
            terminalState = lastError = null;
            historySaveFailed = false;
            if (homeMode)
            {
                conversations.Add(selectedConversation);
                homeMode = false;
                ApplyPage();
            }
            activeTurn = selectedConversation.Begin(DesktopProtocol.Redact(prompt, secrets));
            selectedConversation.Draft = string.Empty;
            task.Clear();
            conversationTitle.Text = selectedConversation.Title;
            UpdateConversationList();
            RenderConversation();
            SaveConversation();
            SetStatus("正在启动本地执行器……");

            // 在屏幕授权和首次采集前恢复工作桌面，避免预演或 Drive 使用面板本身作为任务目标。
            // 最小化仍保留任务栏入口，双击 Esc 由 Rust 全局监听。
            WindowState = FormWindowState.Minimized;
            try
            {
                process = new DesktopProcess(executable, drive ? "drive" : "dry-run", overrideId, vendor.Key, key,
                    address, target.Text.Trim(), (int)taskMinutes.Value * 60,
                    line => Post(() => Receive(line)), code => Post(() => Completed(code)),
                    error => Post(() => { if (!stopping) WriteLog(error); }), drive && taskAuto.Checked);
                process.Send(request);
            }
            catch (Exception error)
            {
                if (!(error is System.ComponentModel.Win32Exception || error is IOException || error is InvalidOperationException)) throw;
                WindowState = FormWindowState.Normal;
                SetStatus("无法启动桌面执行器。");
                WriteLog(error.Message);
                activeTurn.State = "failed";
                RefreshActiveTurn();
                activeTurn = null;
                activeView = null;
            }
            UpdateControls();
        }

        private void RememberInheritedSecrets()
        {
            var keys = Environment.GetEnvironmentVariables();
            foreach (string name in keys.Keys)
            {
                if (name.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) || name.Equals("FREEFALL_OWNER_TOKEN", StringComparison.OrdinalIgnoreCase))
                {
                    var value = keys[name] as string;
                    if (!string.IsNullOrEmpty(value)) secrets.Add(value);
                }
            }
        }

        private void Receive(string line)
        {
            var message = DesktopProtocol.Decode(line);
            if (message == null) return;
            var body = DesktopProtocol.Redact(message.Get("message") ?? string.Empty, secrets);
            switch (message.Type)
            {
                case "status": HandleStatus(message.Get("state"), body); break;
                case "consent": case "confirm": RequestApproval(message, body); break;
                case "confirm_closed":
                    if (pending != null && pending.Id == message.Get("id")) pending.Withdraw();
                    break;
                case "log": WriteLog(body); break;
                case "reply":
                    if (activeTurn != null) { activeTurn.AddReply(body); RefreshActiveTurn(); }
                    break;
                case "error": lastError = body; WriteLog("发生错误  " + body); break;
            }
        }

        private void HandleStatus(string state, string detail)
        {
            switch (state)
            {
                case "start": SetStatus("正在准备任务"); break;
                case "running":
                    taskRunning = true;
                    paused = pauseRequested = false;
                    if (!stopping) SetStatus("执行中");
                    PauseWhenPanelIsVisible();
                    break;
                case "paused":
                    paused = true;
                    pauseRequested = false;
                    if (!stopping) SetStatus("已暂停");
                    break;
                case "done": case "needs_input": case "stopped": case "failed":
                    taskRunning = false;
                    terminalState = state;
                    break;
            }
            if (detail.Length > 0) WriteLog(detail);
            UpdateControls();
        }

        private void RequestApproval(DesktopMessage message, string body)
        {
            var id = message.Get("id");
            if (string.IsNullOrEmpty(id) || stopping || process == null) return;
            if (pending != null)
            {
                if (pending.Id != id) process.Send(DesktopProtocol.Encode("answer", "id", id, false));
                return;
            }
            var highRisk = message.Type == "confirm";
            var scope = message.Get("scope");
            var title = highRisk ? "高风险操作确认" : scope == "task_auto" ? "授权本次全自动任务" : scope == "drive" ? "授权本次桌面操作" : "屏幕共享授权";
            if (highRisk && !message.Countdown.HasValue)
            {
                process.Send(DesktopProtocol.Encode("answer", "id", id, false));
                WriteLog("审批期限无效，已拒绝该操作。");
                return;
            }
            var previous = ForegroundWindow.Current;
            var askingProcess = process;
            var dialog = new PromptDialog(id, title, body, message.Countdown, highRisk);
            pending = dialog;
            UpdateTakeoverIndicator();
            dialog.StopRequested += StopTask;
            dialog.FormClosed += (sender, args) =>
            {
                pending = null;
                if (dialog.Withdrawn || stopping || process != askingProcess)
                {
                    UpdateTakeoverIndicator();
                    return;
                }
                // 必须先让审批窗口退出并让系统恢复前台，再把用户选择发送给执行器。
                Post(() =>
                {
                    if (process != askingProcess || stopping) return;
                    var approved = dialog.Result;
                    // 用户可能为处理初始授权恢复了主窗口。授权通过时先最小化，
                    // 因为执行器明确拒绝把含模型配置的面板作为任务画面。
                    if (approved && !highRisk) WindowState = FormWindowState.Minimized;
                    // 尽量还原授权前的工作窗口；高风险命令在还原失败时提交拒绝。
                    if (approved && !ForegroundWindow.Restore(previous, Handle, highRisk && dialog.ApprovedFromForeground) && highRisk)
                    {
                        WriteLog("审批后未恢复到原窗口，已拒绝该操作。");
                        approved = false;
                    }
                    process.Send(DesktopProtocol.Encode("answer", "id", id, approved));
                    UpdateTakeoverIndicator();
                });
            };
            dialog.Show();
        }

        private void StopTask()
        {
            if (process == null || stopping) return;
            stopping = true;
            process.Send(DesktopProtocol.Encode("stop"));
            if (pending != null) pending.Withdraw();
            SetStatus("正在停止并释放输入……");
            UpdateControls();
        }

        private void PauseWhenPanelIsVisible()
        {
            // 恢复控制面板意味着用户正在接管工作区，主动暂停以免面板
            // 遮挡目标窗口时继续等待旧任务画面。
            if (taskRunning && WindowState != FormWindowState.Minimized && !paused) PauseTask();
        }

        private void PauseTask()
        {
            if (process == null || stopping || paused || pauseRequested) return;
            pauseRequested = true;
            process.Send(DesktopProtocol.Encode("pause"));
            SetStatus("正在暂停……");
            UpdateControls();
        }

        private void Completed(int code)
        {
            var wasStopping = stopping;
            process = null;
            paused = pauseRequested = taskRunning = stopping = false;
            if (pending != null) pending.Withdraw();
            string outcome;
            if (terminalState == "needs_input" && code == 0) { outcome = "needs_input"; SetStatus("等待补充信息"); }
            else if (terminalState == "done" && code == 0) { outcome = "done"; SetStatus("任务会话结束"); }
            else if (terminalState == "stopped" || wasStopping && code == 0) { outcome = "stopped"; SetStatus("已停止"); }
            else
            {
                outcome = "failed";
                SetStatus("任务执行失败");
                if (lastError == null) WriteLog("执行器已退出，代码 " + code + "。");
            }
            if (activeTurn != null)
            {
                activeTurn.State = outcome;
                selectedConversation.UpdatedUtc = DateTime.UtcNow;
                RefreshActiveTurn();
                UpdateConversationList();
                activeTurn = null;
                activeView = null;
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            UpdateControls();
            secrets.Clear();
            if (closing) Close();
            else task.Focus();
        }

        private void OnClosing(object sender, FormClosingEventArgs args)
        {
            if (process == null) return;
            if (args.CloseReason == CloseReason.WindowsShutDown)
            {
                StopTask();
                return;
            }
            // 等待 Rust 正常释放鼠标和按键，避免直接结束执行器留下按下的输入。
            args.Cancel = true;
            closing = true;
            StopTask();
        }

        private void UpdateControls()
        {
            var idle = process == null && !checking;
            var vendor = provider.SelectedItem as Provider;
            UpdateProviderSummary();
            check.Enabled = idle;
            task.Enabled = target.Enabled = provider.Enabled = mode.Enabled = start.Enabled = idle;
            conversationList.Enabled = newConversation.Enabled = idle;
            logo.Enabled = idle;
            sidebarToggle.Enabled = !homeMode || conversations.Count != 0;
            start.Text = homeMode ? "开始任务" : "发送";
            taskAuto.Enabled = idle && mode.SelectedIndex == 1;
            taskMinutes.Enabled = idle;
            model.Enabled = idle && vendor != null && vendor.Id != null;
            endpoint.Enabled = idle && vendor != null && vendor.AllowsEndpoint;
            apiKey.Enabled = idle && vendor != null && vendor.Key != null;
            saveConnection.Enabled = idle;
            forgetKey.Enabled = idle && vendor != null && vendor.Key != null;
            stop.Enabled = process != null && !stopping;
            pause.Enabled = stop.Enabled && !pauseRequested;
            pause.Text = paused ? "继续" : "暂停";
            UpdateTakeoverIndicator();
        }

        private void UpdateTakeoverIndicator()
        {
            if (process == null || mode.SelectedIndex != 1 || !taskRunning || paused || pauseRequested || stopping ||
                pending != null || WindowState != FormWindowState.Minimized)
            {
                takeoverIndicator.Hide();
                return;
            }
            var visible = takeoverIndicator.Show();
            if ((!visible || takeoverIndicator.CompatibilityMode) && !indicatorWarningShown)
            {
                indicatorWarningShown = true;
                WriteLog(visible ? "已启用兼容的边缘泛光、顶部 Agent 提示和光标。" :
                    "已切换为兼容的任务栏接管提示，仍可连按两次 Esc 停止任务。" + takeoverIndicator.LastFailure);
            }
        }

        private void SetStatus(string value)
        {
            status.Text = value;
            status.ForeColor = value.Contains("失败") || value.Contains("无法") || value.Contains("拒绝")
                ? Danger : value == "执行中" || value.Contains("通过") || value == "任务会话结束"
                    ? Accent : DesktopTheme.Muted;
            if (homeMode && composerExample != null)
            {
                var showStatus = value != "就绪" && !value.StartsWith("已恢复当前 Windows 用户", StringComparison.Ordinal);
                composerExample.Text = showStatus ? value : HomeExample;
                composerExample.ForeColor = showStatus ? status.ForeColor : DesktopTheme.Muted;
            }
        }

        private void RestoreConnections()
        {
            try
            {
                savedConnections = credentialCache.Load();
                restoringCredential = true;
                for (var i = 0; i < provider.Items.Count; i++)
                {
                    var vendor = (Provider)provider.Items[i];
                    if ((vendor.Id ?? string.Empty) != savedConnections.ActiveProvider) continue;
                    provider.SelectedIndex = i;
                    break;
                }
                DisplayConnection((Provider)provider.SelectedItem);
            }
            catch (Exception)
            {
                DisplayConnection((Provider)provider.SelectedItem);
                ReportConnection("无法读取保存的连接，可重新填写并保存。");
            }
            finally { restoringCredential = false; }
        }

        private string CurrentEndpoint(Provider vendor)
        {
            if (!vendor.AllowsEndpoint) return string.Empty;
            var address = CredentialCache.NormalizeEndpoint(endpoint.Text);
            return address.Length == 0 ? vendor.DefaultEndpoint : address;
        }

        private string ExecutionKey(Provider vendor)
        {
            var key = apiKey.Text.Trim();
            // Explicitly configured gateways may use the selected service's
            // environment key, just as they can use the entered key.
            if (key.Length == 0 && vendor.Key != null)
            {
                key = Environment.GetEnvironmentVariable(vendor.Key) ?? string.Empty;
                if (key.Length == 0 && vendor.Id == "anthropic") key = Environment.GetEnvironmentVariable("CLAUDE_API_KEY") ?? string.Empty;
                if (key.Length == 0 && vendor.Id == "gemini") key = Environment.GetEnvironmentVariable("GOOGLE_API_KEY") ?? string.Empty;
                if (key.Length == 0 && (vendor.Id == "lmstudio" || vendor.Id == "vllm")) key = Environment.GetEnvironmentVariable("OPENAI_COMPATIBLE_API_KEY") ?? string.Empty;
            }
            return key;
        }

        private void RememberDraft()
        {
            if (displayedProvider == null || displayedProvider.Id == null) return;
            connectionDrafts[displayedProvider.Id] = new CachedCredential(displayedProvider.Id, model.Text,
                endpoint.Text, apiKey.Text);
        }

        private void DisplayConnection(Provider vendor)
        {
            displayedProvider = vendor;
            CachedCredential profile = null;
            var isDraft = vendor.Id != null && connectionDrafts.TryGetValue(vendor.Id, out profile);
            if (!isDraft && vendor.Id != null) savedConnections.Profiles.TryGetValue(vendor.Id, out profile);
            restoringCredential = true;
            try
            {
                model.Text = profile == null ? string.Empty : profile.Model;
                endpoint.Text = profile == null ? vendor.DefaultEndpoint ?? string.Empty : profile.Endpoint;
                apiKey.Text = profile == null ? string.Empty : profile.Key;
            }
            finally { restoringCredential = false; }
            ReportConnection(isDraft ? "已恢复该服务的编辑内容。" : profile != null ? "已恢复保存的连接信息。" : "连接信息可加密保存到本机。");
        }

        private void ConnectionEdited()
        {
            if (restoringCredential || displayedProvider == null) return;
            ReportConnection("连接信息已修改，点击保存连接后可在重启时恢复。");
        }

        private void ReportConnection(string message)
        {
            connectionStatus.Text = message;
            connectionStatus.ForeColor = message.Contains("失败") || message.Contains("拒绝") || message.Contains("无效") || message.Contains("无法")
                ? Danger : message.Contains("通过") || message.Contains("已保存") ? Accent : DesktopTheme.Muted;
        }

        private bool ValidateConnection(Provider vendor, out string spec, out string address)
        {
            address = CurrentEndpoint(vendor);
            if (!vendor.TrySpec(model.Text, out spec))
            {
                SetSettingsVisible(true); ReportConnection("请填写所选模型服务的模型 ID。"); model.Focus(); return false;
            }
            if (!vendor.AllowsEndpoint) return true;
            if (!CredentialCache.IsValidEndpoint(address))
            {
                SetSettingsVisible(true); ReportConnection("服务端点无效，请填写完整的 HTTP 或 HTTPS 地址，密钥请单独填写。"); endpoint.Focus(); return false;
            }
            return true;
        }

        private ConnectionSettings CopySavedConnections()
        {
            var copy = new ConnectionSettings { ActiveProvider = savedConnections.ActiveProvider };
            foreach (var profile in savedConnections.Profiles) copy.Profiles.Add(profile.Key, profile.Value);
            return copy;
        }

        private void SaveConnection()
        {
            var vendor = (Provider)provider.SelectedItem;
            string spec, address;
            if (!ValidateConnection(vendor, out spec, out address)) return;
            try
            {
                var updated = CopySavedConnections();
                updated.ActiveProvider = vendor.Id ?? string.Empty;
                if (vendor.Id != null) updated.Profiles[vendor.Id] = new CachedCredential(vendor.Id, model.Text.Trim(), address,
                    apiKey.Text.Trim());
                credentialCache.Save(updated);
                savedConnections = updated;
                RememberDraft();
                ReportConnection("连接信息已保存，API 密钥由当前 Windows 用户加密保护。");
            }
            catch (Exception) { ReportConnection("连接信息保存失败，请检查本地存储权限。"); }
        }

        private void ClearCachedCredential()
        {
            try
            {
                var vendor = (Provider)provider.SelectedItem;
                CachedCredential saved;
                if (vendor.Id != null && savedConnections.Profiles.TryGetValue(vendor.Id, out saved))
                {
                    var updated = CopySavedConnections();
                    updated.Profiles[vendor.Id] = new CachedCredential(saved.Provider, saved.Model, saved.Endpoint, string.Empty);
                    credentialCache.Save(updated);
                    savedConnections = updated;
                }
                apiKey.Clear();
                RememberDraft();
                ReportConnection("已清除当前服务的密钥缓存，模型与端点已保留。");
            }
            catch (Exception) { ReportConnection("密钥缓存清除失败，请重试。"); }
        }

        private void WriteLog(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return;
            var safe = DesktopProtocol.Redact(detail, secrets);
            if (activeTurn == null) return;
            activeTurn.AddLog(safe);
            RefreshActiveTurn();
        }

        private void RefreshActiveTurn()
        {
            if (activeView != null) activeView.RefreshTurn();
            ScrollConversationToEnd();
            SaveConversation();
        }

        private void Post(Action action)
        {
            if (IsDisposed || Disposing) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { } // 系统正在关闭窗体时忽略后续 UI 回调，子进程仍自行清理。
        }

        internal sealed class Provider
        {
            internal readonly string Id;
            internal readonly string Key;
            internal readonly string DefaultEndpoint;
            private readonly string label;

            internal Provider(string label, string id, string key, string defaultEndpoint) { this.label = label; Id = id; Key = key; DefaultEndpoint = defaultEndpoint; }
            internal bool AllowsEndpoint { get { return Id != null; } }

            internal bool TrySpec(string model, out string spec)
            {
                spec = null;
                if (Id == null) return true;
                var name = (model ?? string.Empty).Trim();
                if (name.Length == 0) return false;
                spec = Id + ":" + name;
                return true;
            }

            public override string ToString() { return label; }
        }
    }

    internal static class ForegroundWindow
    {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

        internal static IntPtr Current { get { return GetForegroundWindow(); } }

        internal static bool Restore(IntPtr target, IntPtr panel, bool approvedFromForeground)
        {
            if (target == IntPtr.Zero || target == panel) return false;
            var current = Current;
            if (current == target) return true;
            // 点击前台批准弹窗时，Windows 关闭弹窗可能自动激活另一个窗口。
            // 此次明确批准允许还原原工作窗口，执行器仍会再次核对窗口身份和目标。
            if (current != IntPtr.Zero && current != panel && !approvedFromForeground) return false;
            SetForegroundWindow(target);
            return Current == target;
        }
    }
}
