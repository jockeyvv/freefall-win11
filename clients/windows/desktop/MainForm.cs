using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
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

        private readonly TextBox task = Input(true);
        private readonly TextBox target = Input(false);
        private readonly TextBox model = Input(false);
        private readonly TextBox apiKey = Input(false);
        private readonly TextBox endpoint = Input(false);
        private readonly NumericUpDown taskMinutes = new NumericUpDown { Minimum = 1, Maximum = 60, Value = 10, Dock = DockStyle.Fill };
        private readonly CheckBox rememberKey = new CheckBox { Text = "记住密钥（当前 Windows 用户）", AutoSize = true };
        private readonly Button forgetKey = ButtonWith("清除密钥缓存", Secondary);
        private readonly CredentialCache credentialCache;
        private bool restoringCredential;
        private readonly ComboBox provider = Selection();
        private readonly ComboBox mode = Selection();
        private readonly CheckBox taskAuto = new CheckBox { Text = "一次授权，全自动执行", Checked = true, AutoSize = true };
        private readonly Button start = ButtonWith("开始任务", Accent);
        private readonly Button check = ButtonWith("测试 OpenAI 视觉", Secondary);
        private bool checking;
        private readonly Button pause = ButtonWith("暂停", Secondary);
        private readonly Button stop = ButtonWith("紧急停止", Danger);
        private readonly TextBox log = Input(true);
        private readonly Label status = Caption("就绪");
        private readonly Label providerSummary = Caption(string.Empty);
        private readonly Button settingsToggle = ButtonWith("模型设置", Secondary);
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
        private string terminalState;
        private string lastError;

        internal MainForm() : this(CredentialCache.ForCurrentUser()) { }

        internal MainForm(CredentialCache cache)
        {
            credentialCache = cache;
            Text = "Freefall 桌面操作";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Microsoft YaHei UI", 10.0f);
            BackColor = Surface;
            ForeColor = Ink;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1130, 760);
            MinimumSize = new Size(920, 690);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;

            mode.Items.AddRange(new object[] { "预演（Dry-run）", "实际操作（Drive）" });
            mode.SelectedIndex = 0;
            provider.Items.AddRange(new object[]
            {
                new Provider("沿用 Freefall 配置", null, null), new Provider("OpenAI", "openai", "OPENAI_API_KEY"),
                new Provider("Anthropic", "anthropic", "ANTHROPIC_API_KEY"), new Provider("Gemini", "gemini", "GEMINI_API_KEY"),
                new Provider("OpenRouter", "openrouter", "OPENROUTER_API_KEY"), new Provider("DeepSeek", "deepseek", "DEEPSEEK_API_KEY"),
                new Provider("OpenAI 兼容服务", "openai-compatible", "OPENAI_COMPATIBLE_API_KEY"),
                new Provider("Ollama", "ollama", "OLLAMA_API_KEY"), new Provider("LM Studio", "lmstudio", null),
                new Provider("vLLM", "vllm", null), new Provider("Vercel AI Gateway", "vercel", "AI_GATEWAY_API_KEY")
            });
            provider.SelectedIndex = 0;
            apiKey.UseSystemPasswordChar = true;
            apiKey.AccessibleName = "API 密钥";
            task.AccessibleName = "任务指令";
            task.BorderStyle = BorderStyle.None;
            task.BackColor = Color.White;
            task.Font = new Font(Font.FontFamily, 12f);
            log.AccessibleName = "任务状态与执行日志";
            log.ReadOnly = true;
            log.ScrollBars = ScrollBars.Vertical;
            log.BorderStyle = BorderStyle.None;
            log.BackColor = Color.FromArgb(248, 251, 255);
            log.TextChanged += (sender, args) => ReflowWorkspace();
            status.AutoEllipsis = true;
            status.Dock = DockStyle.Fill;

            SuspendLayout();
            Controls.Add(BuildLayout());
            ResumeLayout();
            provider.SelectedIndexChanged += (sender, args) =>
            {
                if (restoringCredential) return;
                // 切换服务时清除临时密钥，防止上一服务的密钥发到另一接收方。
                restoringCredential = true;
                apiKey.Clear();
                endpoint.Clear();
                if (((Provider)provider.SelectedItem).Id == "openai")
                    endpoint.Text = "https://api.openai.com/v1";
                rememberKey.Checked = ((Provider)provider.SelectedItem).Id == "openai";
                restoringCredential = false;
                RestoreCredential(false);
                UpdateControls();
            };
            model.TextChanged += (sender, args) => UpdateProviderSummary();
            mode.SelectedIndexChanged += (sender, args) => UpdateControls();
            endpoint.TextChanged += (sender, args) =>
            {
                if (restoringCredential) return;
                if (apiKey.Text.Length != 0)
                {
                    apiKey.Clear();
                    SetStatus("服务端点已改变，请重新填写该端点的密钥。");
                }
                UpdateControls();
            };
            rememberKey.CheckedChanged += (sender, args) =>
            {
                if (!restoringCredential && !rememberKey.Checked) ClearCachedCredential(false);
            };
            forgetKey.Click += (sender, args) => ClearCachedCredential(true);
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
            Resize += (sender, args) => PauseWhenPanelIsVisible();
            FormClosing += OnClosing;
            RestoreCredential(true);
            SetSettingsVisible(((Provider)provider.SelectedItem).Id == null);
            UpdateControls();
        }

        private Control BuildLayout()
        {
            var backdrop = new WorkspaceBackdrop { Dock = DockStyle.Fill };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(30, 18, 30, 12), ColumnCount = 1, RowCount = 3, BackColor = Color.Transparent };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            backdrop.Controls.Add(layout);

            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var wordmark = Caption("Freefall");
            wordmark.Font = new Font("Segoe UI", 19, FontStyle.Bold);
            wordmark.ForeColor = Ink;
            wordmark.Anchor = AnchorStyles.Left;
            wordmark.Margin = Padding.Empty;
            providerSummary.AutoSize = false;
            providerSummary.AutoEllipsis = true;
            providerSummary.Dock = DockStyle.Fill;
            providerSummary.TextAlign = ContentAlignment.MiddleRight;
            providerSummary.Margin = new Padding(16, 0, 14, 0);
            settingsToggle.Anchor = AnchorStyles.Right;
            settingsToggle.Margin = Padding.Empty;
            header.Controls.Add(wordmark, 0, 0);
            header.Controls.Add(providerSummary, 1, 0);
            header.Controls.Add(settingsToggle, 2, 0);
            layout.Controls.Add(header, 0, 0);

            workspaceColumns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            workspaceColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            workspaceColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
            workArea = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Color.Transparent };
            workspaceContent = BuildWorkspace();
            workArea.Controls.Add(workspaceContent);
            workArea.Resize += (sender, args) => ReflowWorkspace();
            workspaceColumns.Controls.Add(workArea, 0, 0);
            settingsPane = BuildSettingsPane();
            workspaceColumns.Controls.Add(settingsPane, 1, 0);
            layout.Controls.Add(workspaceColumns, 0, 1);

            var hint = Caption("连按两次 Esc 可停止任务  ·  恢复控制面板时自动暂停");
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
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 162));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 216));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var hero = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.Transparent, Margin = Padding.Empty };
            hero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            hero.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            hero.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            hero.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            var mark = new AgentMark { Anchor = AnchorStyles.None, Margin = Padding.Empty };
            var heading = new Label { Text = "桌面操作 Agent", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font(Font.FontFamily, 26f, FontStyle.Bold), ForeColor = Ink, BackColor = Color.Transparent, Margin = Padding.Empty };
            var subtitle = Caption("描述你的任务，Freefall 会观察屏幕并操作 Windows 应用。");
            subtitle.AutoSize = false;
            subtitle.Dock = DockStyle.Fill;
            subtitle.TextAlign = ContentAlignment.TopCenter;
            subtitle.Margin = Padding.Empty;
            hero.Controls.Add(mark, 0, 0);
            hero.Controls.Add(heading, 0, 1);
            hero.Controls.Add(subtitle, 0, 2);
            content.Controls.Add(hero, 0, 0);

            var composer = new WorkspaceCard { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
            var composerLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.White, Margin = Padding.Empty };
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            composerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            var title = SectionTitle("任务指令");
            var example = Caption("例如：打开计算器，计算 17 × 23 并核对结果。");
            example.Margin = Padding.Empty;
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
            composerLayout.Controls.Add(example, 0, 1);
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
            content.Controls.Add(composer, 0, 1);

            var activity = new WorkspaceCard { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 2) };
            var activityLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Color.White, Margin = Padding.Empty };
            activityLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
            activityLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = Color.White };
            details.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            details.Controls.Add(SectionTitle("执行日志"), 0, 0);
            status.AutoSize = false;
            status.TextAlign = ContentAlignment.MiddleRight;
            status.Margin = new Padding(8, 0, 0, 0);
            details.Controls.Add(status, 1, 0);
            activityLayout.Controls.Add(details, 0, 0);
            log.Margin = new Padding(0, 6, 0, 0);
            activityLayout.Controls.Add(log, 0, 1);
            activity.Controls.Add(activityLayout);
            content.Controls.Add(activity, 0, 2);
            return content;
        }

        private void ReflowWorkspace()
        {
            if (workArea == null || workspaceContent == null) return;
            var width = Math.Max(0, Math.Min(workArea.ClientSize.Width - 12, ScaleWidth(860)));
            var hasLog = log.TextLength != 0;
            var height = hasLog ? workArea.ClientSize.Height : Math.Min(workArea.ClientSize.Height, ScaleWidth(447));
            var top = hasLog ? 0 : Math.Max(0, (workArea.ClientSize.Height - height) / 2 - ScaleWidth(10));
            log.Visible = hasLog;
            workspaceContent.Bounds = new Rectangle((workArea.ClientSize.Width - width) / 2, top, width, height);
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
            options.Controls.Add(Field("模型 ID（ChatGPT 订阅可留空）", model), 0, 2);
            options.Controls.Add(Field("服务端点（可选）", endpoint), 0, 3);
            options.Controls.Add(Field("API 密钥（可选）", apiKey), 0, 4);
            rememberKey.Margin = new Padding(0, 2, 0, 9);
            rememberKey.ForeColor = DesktopTheme.Muted;
            options.Controls.Add(rememberKey, 0, 5);
            forgetKey.Dock = DockStyle.Top;
            forgetKey.Margin = new Padding(0, 1, 0, 8);
            options.Controls.Add(forgetKey, 0, 6);
            check.Dock = DockStyle.Top;
            check.Margin = new Padding(0, 0, 0, 17);
            options.Controls.Add(check, 0, 7);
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
            settingsVisible = visible;
            workspaceColumns.SuspendLayout();
            settingsPane.Visible = visible;
            workspaceColumns.ColumnStyles[1].Width = visible ? ScaleWidth(345) : 0;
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
            if (endpoint.Text.Trim().TrimEnd('/') != "https://api.openai.com/v1")
            {
                SetStatus("此测试仅支持官方端点 https://api.openai.com/v1");
                return;
            }
            var name = model.Text.Trim();
            var key = apiKey.Text.Trim();
            if (name.Length == 0 || key.Length == 0)
            {
                SetStatus("请填写模型 ID 和新密钥。测试不会读取已有密钥。");
                return;
            }
            if (MessageBox.Show(this, "向 OpenAI 官方接口发送一张程序生成的纯色图，可能产生少量费用。不会截屏。继续吗？",
                "测试视觉模型", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            checking = true;
            UpdateControls();
            SaveCredential((Provider)provider.SelectedItem, key);
            SetStatus("正在测试视觉模型……");
            try
            {
                var result = await System.Threading.Tasks.Task.Run(() => VisionCheck.Run(name, key));
                if (!IsDisposed) { SetStatus(result); WriteLog(result); }
            }
            catch (Exception)
            {
                if (!IsDisposed) SetStatus("无法启动测试，请检查 Brain 安装和 Python 路径。");
            }
            finally
            {
                checking = false;
                if (!IsDisposed) UpdateControls();
            }
        }

        private void StartTask()
        {
            if (process != null) return;
            if (string.IsNullOrWhiteSpace(task.Text)) { SetStatus("请输入任务指令。"); task.Focus(); return; }
            if (!File.Exists(executable)) { SetStatus("未找到同目录的 freefall-windows.exe。"); return; }
            var vendor = (Provider)provider.SelectedItem;
            string overrideId;
            if (!vendor.TrySpec(model.Text, out overrideId)) { SetStatus("请填写所选模型服务的模型 ID。"); model.Focus(); return; }

            var drive = mode.SelectedIndex == 1;
            var request = DesktopProtocol.Encode("task", "text", task.Text);
            var key = apiKey.Text;
            secrets.Clear();
            if (key.Length != 0) secrets.Add(key);
            RememberInheritedSecrets();
            paused = pauseRequested = taskRunning = stopping = false;
            terminalState = lastError = null;
            log.Clear();
            SaveCredential(vendor, key);
            SetStatus("正在启动本地执行器……");

            // 在屏幕授权和首次采集前恢复工作桌面，避免预演或 Drive 使用面板本身作为任务目标。
            // 最小化仍保留任务栏入口，双击 Esc 由 Rust 全局监听。
            WindowState = FormWindowState.Minimized;
            try
            {
                process = new DesktopProcess(executable, drive ? "drive" : "dry-run", overrideId, vendor.Key, key,
                    vendor.AllowsEndpoint ? endpoint.Text.Trim() : null, target.Text.Trim(), (int)taskMinutes.Value * 60,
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
                case "reply": WriteLog("模型回复  " + body); break;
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
            dialog.StopRequested += StopTask;
            dialog.FormClosed += (sender, args) =>
            {
                pending = null;
                if (dialog.Withdrawn || stopping || process != askingProcess) return;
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
            if (terminalState == "needs_input" && code == 0) SetStatus("等待补充信息");
            else if (terminalState == "done" && code == 0) SetStatus("任务会话结束");
            else if (terminalState == "stopped" || wasStopping && code == 0) SetStatus("已停止");
            else
            {
                SetStatus("任务执行失败");
                if (lastError == null) WriteLog("执行器已退出，代码 " + code + "。");
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            UpdateControls();
            secrets.Clear();
            if (closing) Close();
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
            check.Visible = vendor != null && vendor.Id == "openai";
            check.Enabled = idle;
            task.Enabled = target.Enabled = provider.Enabled = mode.Enabled = start.Enabled = idle;
            taskAuto.Enabled = idle && mode.SelectedIndex == 1;
            taskMinutes.Enabled = idle;
            model.Enabled = idle && vendor != null && vendor.Id != null;
            endpoint.Enabled = idle && vendor != null && vendor.AllowsEndpoint;
            apiKey.Enabled = idle && vendor != null && vendor.Key != null;
            rememberKey.Enabled = idle && vendor != null && vendor.Key != null && CredentialCache.CanRemember(endpoint.Text.Trim());
            forgetKey.Enabled = idle;
            stop.Enabled = process != null && !stopping;
            pause.Enabled = stop.Enabled && !pauseRequested;
            pause.Text = paused ? "继续" : "暂停";
        }

        private void SetStatus(string value)
        {
            status.Text = value;
            status.ForeColor = value.Contains("失败") || value.Contains("无法") || value.Contains("拒绝")
                ? Danger : value == "执行中" || value.Contains("通过") || value == "任务会话结束"
                    ? Accent : DesktopTheme.Muted;
        }

        private void RestoreCredential(bool initial)
        {
            try
            {
                var saved = credentialCache.Load();
                if (saved == null) return;
                for (var i = 0; i < provider.Items.Count; i++)
                {
                    var vendor = (Provider)provider.Items[i];
                    if (vendor.Id != saved.Provider || vendor.Key == null || (!initial && i != provider.SelectedIndex)) continue;
                    restoringCredential = true;
                    try
                    {
                        provider.SelectedIndex = i;
                        model.Text = saved.Model;
                        endpoint.Text = saved.Endpoint;
                        apiKey.Text = saved.Key;
                        rememberKey.Checked = true;
                        SetStatus("已恢复当前 Windows 用户的加密密钥缓存。");
                    }
                    finally { restoringCredential = false; }
                    return;
                }
            }
            catch (Exception) { SetStatus("无法读取密钥缓存，可重新填写密钥或清除缓存。"); }
        }

        private void SaveCredential(Provider vendor, string key)
        {
            if (!rememberKey.Checked || vendor.Key == null || string.IsNullOrWhiteSpace(key)) return;
            if (!CredentialCache.CanRemember(endpoint.Text.Trim()))
            {
                WriteLog("密钥缓存需要填写明确的 HTTPS 或本地回环服务端点。");
                return;
            }
            try
            {
                credentialCache.Save(new CachedCredential(vendor.Id, model.Text.Trim(), endpoint.Text.Trim(), key));
                WriteLog("密钥已保存到当前 Windows 用户的加密缓存。");
            }
            catch (Exception) { WriteLog("密钥缓存写入失败，本次任务仍可执行。"); }
        }

        private void ClearCachedCredential(bool clearField)
        {
            try
            {
                if (!clearField)
                {
                    var saved = credentialCache.Load();
                    if (saved == null || saved.Provider != ((Provider)provider.SelectedItem).Id) return;
                }
                credentialCache.Clear();
                if (clearField)
                {
                    restoringCredential = true;
                    apiKey.Clear();
                    rememberKey.Checked = false;
                    restoringCredential = false;
                }
                SetStatus("密钥缓存已清除。");
            }
            catch (Exception) { SetStatus("密钥缓存清除失败，请重试。"); }
        }

        private void WriteLog(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return;
            log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + DesktopProtocol.Redact(detail, secrets) + Environment.NewLine);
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
            private readonly string label;

            internal Provider(string label, string id, string key) { this.label = label; Id = id; Key = key; }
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
