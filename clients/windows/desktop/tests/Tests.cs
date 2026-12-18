using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Freefall.Desktop
{
    internal static class Tests
    {
        private static void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            Console.WriteLine("通过：" + description);
        }

        private const string ChineseTask = "记事本：你好 🌏\n保留引号\"和反斜杠\\";

        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length != 0)
            {
                if (args[0] == "--test-window") Application.Run(new Form { Text = "Freefall 工作窗口验收夹具" });
                else if (args[0] == "--test-compatible-indicator")
                {
                    using (var indicator = new TakeoverIndicator(true))
                    using (var window = new Form { Text = "Freefall 旧版 Windows 接管提示验收夹具" })
                    {
                        window.Shown += (sender, eventArgs) =>
                        {
                            if (!indicator.Show() || !indicator.CompatibilityMode) { Environment.ExitCode = 1; window.Close(); }
                        };
                        Application.Run(window);
                    }
                }
                else if (args[0] == "--verify-conversations") VerifySmokeConversations(args[1]);
                else if (Environment.GetEnvironmentVariable("FREEFALL_DESKTOP_SMOKE") == "1") RunSmokeFixture(args);
                else RunFixture(args);
                return;
            }
            // 任务描述走 UTF-8 JSON 标准输入，能保留中文、特殊字符和换行。
            var encoded = DesktopProtocol.Encode("task", "text", ChineseTask);
            var decoded = DesktopProtocol.Decode(encoded);
            Check(decoded.Type == "task" && decoded.Get("text") == ChineseTask, "中文任务经过 JSON 往返后内容一致");
            Check(!TakeoverIndicator.SupportsCaptureExclusion("17763") && !TakeoverIndicator.SupportsCaptureExclusion("18362") &&
                !TakeoverIndicator.SupportsCaptureExclusion("18363") && TakeoverIndicator.SupportsCaptureExclusion("19041") &&
                TakeoverIndicator.SupportsCaptureExclusion("19045") && TakeoverIndicator.SupportsCaptureExclusion("26100") &&
                !TakeoverIndicator.SupportsCaptureExclusion(null), "按 Win10 版本选择捕获排除或兼容泛光模式");

            VerifyCredentialCache();
            VerifyConnectionSettings();
            VerifyConversations();

            var confirm = DesktopProtocol.Decode("{\"type\":\"confirm\",\"id\":\"cmd-7\",\"message\":\"发送？\",\"countdown_s\":2.5}");
            Check(confirm.Get("id") == "cmd-7" && confirm.Countdown == 2.5, "审批请求保留关联编号与小数秒期限");
            Check(DesktopProtocol.Decode("不是 JSON") == null, "无效协议行无法触发批准或任务状态切换");
            Check(DesktopProtocol.Decode("{\"type\":1}") == null, "非字符串消息类型无效");

            var clock = 0.0;
            var pending = new Approval(2.5, () => clock);
            clock = 2.5;
            Check(!pending.Complete(true), "达到期限的批准自动以拒绝处理");
            clock = 0;
            pending = new Approval(null, () => clock);
            Check(pending.Complete(true) && !pending.Complete(true), "每个当前审批只能批准一次");

            var secrets = new[] { "sk-hypothetical-only-in-test", "another-test-secret" };
            Check(DesktopProtocol.Redact("错误：another-test-secret", secrets) == "错误：[已隐藏]", "面板屏蔽已知密钥");
            Check(DesktopProtocol.Redact("密钥为空", new List<string> { "", null }) == "密钥为空", "无密钥时保留原诊断");

            var arg = DesktopProtocol.QuoteArgument("C:\\含空格 路径\\带\"引号\\");
            Check(arg == "\"C:\\含空格 路径\\带\\\"引号\\\\\"", "进程参数能正确处理空格、双引号和尾部反斜杠");
            string spec;
            var configured = new MainForm.Provider("沿用 Freefall 配置", null, null, null);
            Check(configured.TrySpec("", out spec) && spec == null && !configured.AllowsEndpoint,
                "沿用配置时不生成覆盖参数");
            var openai = new MainForm.Provider("OpenAI", "openai", "OPENAI_API_KEY", "https://api.openai.com/v1");
            Check(!openai.TrySpec("", out spec) && openai.TrySpec("gpt-4o", out spec) && spec == "openai:gpt-4o" && openai.AllowsEndpoint,
                "OpenAI API 保持模型 ID 必填和可配置端点的行为");
            VerifyRealPipe();
        }

        private static void VerifyCredentialCache()
        {
            var directory = Path.Combine(Path.GetTempPath(), "freefall-credential-test-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "credential.dat");
            var cache = new CredentialCache(path);
            const string endpoint = "https://api.openai.com/v1";
            const string testKey = "synthetic-secret-for-dpapi-test";
            try
            {
                Check(cache.Load().Profiles.Count == 0, "首次启动没有连接缓存时正常返回");
                // Version 2 used one extra HTTP authorization bit per connection.
                // Upgrades must preserve existing model and credential data.
                Directory.CreateDirectory(directory);
                using (var stream = new MemoryStream())
                {
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                    {
                        writer.Write(2); writer.Write("openai-compatible"); writer.Write(1);
                        writer.Write("openai-compatible"); writer.Write("previous-model");
                        writer.Write("http://example.invalid/v1"); writer.Write(testKey); writer.Write(true);
                    }
                    var old = stream.ToArray();
                    var encrypted = System.Security.Cryptography.ProtectedData.Protect(old,
                        Encoding.UTF8.GetBytes("Freefall.Desktop.CredentialCache.v1"), System.Security.Cryptography.DataProtectionScope.CurrentUser);
                    File.WriteAllBytes(path, encrypted);
                    Array.Clear(old, 0, old.Length);
                }
                Check(cache.Load().Profiles["openai-compatible"].Key == testKey && cache.Load().ActiveProvider == "openai-compatible",
                    "迁移旧版 HTTP 连接缓存，保留模型与加密密钥");
                var settings = new ConnectionSettings { ActiveProvider = "openai-compatible" };
                settings.Profiles.Add("openai", new CachedCredential("openai", "gpt-4o", endpoint, testKey));
                settings.Profiles.Add("openai-compatible", new CachedCredential("openai-compatible", "test-model", "http://example.invalid/v1", "other-secret-key"));
                cache.Save(settings);
                var raw = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                Check(!raw.Contains(testKey) && !raw.Contains(endpoint), "缓存文件中没有明文密钥或端点");
                var loaded = new CredentialCache(path).Load();
                var resumed = loaded.Profiles["openai"];
                Check(resumed.Provider == "openai" && resumed.Model == "gpt-4o" && resumed.Endpoint == endpoint && resumed.Key == testKey,
                    "新启动实例可解密并恢复同一用户的配置");
                Check(loaded.ActiveProvider == "openai-compatible" && loaded.Profiles["openai-compatible"].Endpoint == "http://example.invalid/v1" &&
                    loaded.Profiles["openai-compatible"].Key == "other-secret-key", "多个服务独立保存并恢复 HTTP 地址和密钥");
                loaded.Profiles["openai"] = new CachedCredential("openai", "new-model", endpoint, "new-synthetic-key");
                cache.Save(loaded);
                Check(cache.Load().Profiles["openai"].Key == "new-synthetic-key" && cache.Load().Profiles["openai"].Model == "new-model", "新密钥可替换已有缓存");
                Check(!CredentialCache.IsValidEndpoint("") && CredentialCache.IsValidEndpoint("http://example.com/v1") &&
                    !CredentialCache.IsValidEndpoint("https://user:password@example.com/v1") &&
                    CredentialCache.IsValidEndpoint("http://127.0.0.1:8080/v1"), "支持明确的远程与本机 HTTP 地址");
                loaded.Profiles["openai"] = new CachedCredential("openai", "new-model", endpoint, string.Empty);
                cache.Save(loaded);
                Check(cache.Load().Profiles["openai"].Key == string.Empty && cache.Load().Profiles["openai"].Model == "new-model" &&
                    cache.Load().Profiles["openai-compatible"].Key == "other-secret-key", "清除一个服务的密钥仍保留其他连接信息");
                cache.Clear();
                Check(cache.Load().Profiles.Count == 0, "清除后重启实例无法读取已移除的缓存");
            }
            finally
            {
                cache.Clear();
                if (Directory.Exists(directory)) Directory.Delete(directory);
            }
        }

        private static T ControlField<T>(MainForm form, string name) where T : class
        {
            return (T)typeof(MainForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
        }

        private static void InvokeSettingsAction(MainForm form, string name)
        {
            typeof(MainForm).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
        }

        private static void VerifyConnectionSettings()
        {
            var directory = Path.Combine(Path.GetTempPath(), "freefall-settings-test-" + Guid.NewGuid().ToString("N"));
            var cache = new CredentialCache(Path.Combine(directory, "credential.dat"));
            var store = new ConversationStore(Path.Combine(directory, "conversations"));
            try
            {
                using (var form = new MainForm(cache, store))
                {
                    var vendor = ControlField<ComboBox>(form, "provider");
                    var model = ControlField<TextBox>(form, "model");
                    var endpoint = ControlField<TextBox>(form, "endpoint");
                    var key = ControlField<TextBox>(form, "apiKey");
                    var test = ControlField<Button>(form, "check");
                    vendor.SelectedIndex = 6;
                    model.Text = "vision-test";
                    endpoint.Text = "http://gateway.invalid/v1";
                    key.Text = "test-key-1";
                    vendor.SelectedIndex = 1;
                    model.Text = "other-model";
                    key.Text = "test-key-2";
                    vendor.SelectedIndex = 6;
                    Check(model.Text == "vision-test" && endpoint.Text == "http://gateway.invalid/v1" && key.Text == "test-key-1",
                        "切换服务恢复各自未保存的模型、端点和密钥");
                    endpoint.Text = "https://another.invalid/v1";
                    Check(key.Text == "test-key-1", "修改服务端点保留密钥");
                    endpoint.Text = "http://gateway.invalid/v1";
                    InvokeSettingsAction(form, "SaveConnection");
                    Check(cache.Load().Profiles["openai-compatible"].Key == "test-key-1", "点击保存连接同时加密写入模型、端点和密钥");
                    vendor.SelectedIndex = 1;
                    Check(model.Text == "other-model" && key.Text == "test-key-2" && test.Enabled, "其他服务保留编辑内容并支持视觉测试");
                    InvokeSettingsAction(form, "SaveConnection");
                    InvokeSettingsAction(form, "ClearCachedCredential");
                    Check(key.Text == string.Empty && model.Text == "other-model" && endpoint.Text == "https://api.openai.com/v1" &&
                        cache.Load().Profiles["openai-compatible"].Key == "test-key-1", "显式清除密钥只影响当前服务");
                    vendor.SelectedIndex = 6;
                    InvokeSettingsAction(form, "SaveConnection");
                }
                using (var restarted = new MainForm(cache, store))
                {
                    Check(ControlField<ComboBox>(restarted, "provider").SelectedIndex == 6 &&
                        ControlField<TextBox>(restarted, "model").Text == "vision-test" &&
                        ControlField<TextBox>(restarted, "apiKey").Text == "test-key-1" &&
                        ControlField<TextBox>(restarted, "endpoint").Text == "http://gateway.invalid/v1", "重开应用恢复最后保存的 HTTP 连接");
                }
            }
            finally
            {
                cache.Clear();
                if (Directory.Exists(directory)) Directory.Delete(directory);
            }
        }

        private static void VerifyConversations()
        {
            var directory = Path.Combine(Path.GetTempPath(), "freefall-conversation-test-" + Guid.NewGuid().ToString("N"));
            var store = new ConversationStore(directory);
            var first = Conversation.Create();
            var turn = first.Begin("在测试窗口填写中文名字 🌏");
            turn.AddLog("合成的执行日志，不应进入模型上下文");
            turn.AddReply("名字已经填好。");
            turn.AddReply("名字已经填好。");
            turn.State = "done";
            store.Save(first);
            var loaded = new ConversationStore(directory).Load();
            Check(loaded.Count == 1 && loaded[0].Turns.Count == 1 && loaded[0].Turns[0].Reply == "名字已经填好。" &&
                loaded[0].Turns[0].ExecutionLog.Contains("合成的执行日志"), "会话重启后恢复用户消息、执行过程和模型回复，重复回复合并");
            var conversation = loaded[0];
            var context = conversation.Context();
            Check(context.Contains(turn.Prompt) && context.Contains(turn.Reply) && !context.Contains("合成的执行日志"),
                "继续对话只发送之前的用户消息、模型回复和结果，不包含执行日志");
            var encoded = DesktopProtocol.Decode(DesktopProtocol.EncodeTask("继续确认结果", context));
            Check(encoded.Get("text") == "继续确认结果" && encoded.Get("context") == context, "当前任务与历史上下文独立传输");
            conversation.Begin("继续确认结果");
            Check(!conversation.Context().Contains("继续确认结果"), "当前正在执行的消息不重复进入历史上下文");
            store.Save(conversation);
            var other = Conversation.Create();
            var otherTurn = other.Begin("独立任务");
            otherTurn.State = "stopped";
            store.Save(other);
            loaded = store.Load();
            Check(loaded.Count == 2 && loaded.Find(c => c.Id == conversation.Id).Turns[1].State == "interrupted" &&
                !loaded.Find(c => c.Id == other.Id).Context().Contains(turn.Prompt), "会话之间隔离，异常退出的任务标记未完成");
            var raw = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, conversation.Id + ".dat")));
            Check(!raw.Contains(turn.Prompt) && !raw.Contains(turn.Reply), "会话历史使用 Windows 当前用户加密保存");
            foreach (var path in Directory.GetFiles(directory)) File.Delete(path);
            Directory.Delete(directory);
        }

        private static void VerifySmokeConversations(string directory)
        {
            var conversations = new ConversationStore(directory).Load();
            var session = conversations.Find(c => c.Turns.Count == 2 && c.Turns[0].Prompt == "会话测试第一轮");
            Check(conversations.Count == 2 && session != null && session.Turns[0].Reply == "第一轮已完成。" &&
                session.Turns[1].Prompt == "继续上一轮" && session.Turns[1].Reply == "已根据首轮结果继续。" &&
                session.Turns[0].State == "done" && session.Turns[1].State == "done", "两轮真实窗口交互的会话历史正确保存且与其他会话隔离");
        }

        private static void VerifyRealPipe()
        {
            using (var finished = new ManualResetEventSlim())
            using (var received = new ManualResetEventSlim())
            {
                var last = string.Empty;
                int? exitCode = null;
                var child = new DesktopProcess(Assembly.GetExecutingAssembly().Location, "drive", "openai:测试模型",
                    "OPENAI_API_KEY", "fake-secret-for-pipe-test", "https://example.invalid/v1", "中文 记事本", 600,
                    line => { last = line; received.Set(); }, code => { exitCode = code; finished.Set(); },
                    error => { throw new IOException(error); });
                child.Send(DesktopProtocol.Encode("task", "text", ChineseTask));
                Check(received.Wait(TimeSpan.FromSeconds(10)) && DesktopProtocol.Decode(last).Type == "confirm",
                    "真实子进程收到 UTF-8 任务及隔离的密钥和端点配置，回传确认请求");
                child.Send(DesktopProtocol.Encode("answer", "id", "cmd-7", false));
                child.Send(DesktopProtocol.Encode("stop"));
                Check(finished.Wait(TimeSpan.FromSeconds(10)) && exitCode == 0 && DesktopProtocol.Decode(last).Get("state") == "stopped",
                    "拒绝与停止写入真实管道，退出通知在最终状态之后到达");
            }
        }

        // 跨进程测试替身只确认 Windows 管道和参数行为，不驱动系统桌面，也不连接真实模型。
        private static void RunFixture(string[] args)
        {
            var encoding = new UTF8Encoding(false, true);
            using (var input = new StreamReader(Console.OpenStandardInput(), encoding, false))
            using (var output = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true })
            {
                var task = DesktopProtocol.Decode(input.ReadLine());
                var valid = args.Length == 9 && args[4] == "openai:测试模型" && args[6] == "中文 记事本"
                    && args[7] == "--seconds" && args[8] == "600" && Environment.GetEnvironmentVariable("FREEFALL_MAX_SECONDS") == "600"
                    && Environment.GetEnvironmentVariable("OPENAI_API_KEY") == "fake-secret-for-pipe-test"
                    && Environment.GetEnvironmentVariable("FREEFALL_OPENAI_BASE_URL") == "https://example.invalid/v1"
                    && task != null && task.Type == "task" && task.Get("text") == ChineseTask;
                if (!valid) { Environment.ExitCode = 1; return; }
                output.WriteLine("{\"type\":\"confirm\",\"id\":\"cmd-7\",\"message\":\"发送？\",\"countdown_s\":2.5}");
                var answer = input.ReadLine();
                var stop = DesktopProtocol.Decode(input.ReadLine());
                if (!IsAnswer(answer, "cmd-7", false) || stop == null || stop.Type != "stop")
                {
                    Environment.ExitCode = 1;
                    return;
                }
                output.WriteLine("{\"type\":\"status\",\"state\":\"stopped\",\"message\":\"已停止\"}");
            }
        }

        private static void RunSmokeFixture(string[] args)
        {
            var encoding = new UTF8Encoding(false, true);
            using (var input = new StreamReader(Console.OpenStandardInput(), encoding, false))
            using (var output = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true })
            {
                var task = DesktopProtocol.Decode(input.ReadLine());
                if (args[2] != "drive" || task == null || task.Type != "task") { Environment.ExitCode = 1; return; }
                var automatic = Array.Exists(args, arg => arg == "--task-auto");
                if (automatic)
                {
                    output.WriteLine("{\"type\":\"consent\",\"scope\":\"task_auto\",\"id\":\"auto-1\",\"message\":\"授权夹具：允许本次全自动任务和屏幕共享？\"}");
                    if (!IsAnswer(input.ReadLine(), "auto-1", true)) { Environment.ExitCode = 1; return; }
                }
                else
                {
                    output.WriteLine("{\"type\":\"consent\",\"scope\":\"drive\",\"id\":\"drive-1\",\"message\":\"授权夹具：允许本次桌面操作？\"}");
                    if (!IsAnswer(input.ReadLine(), "drive-1", true)) { Environment.ExitCode = 1; return; }
                    output.WriteLine("{\"type\":\"consent\",\"scope\":\"screen\",\"id\":\"screen-1\",\"message\":\"授权夹具：允许共享屏幕？\"}");
                    if (!IsAnswer(input.ReadLine(), "screen-1", true)) { Environment.ExitCode = 1; return; }
                }
                output.WriteLine("{\"type\":\"status\",\"state\":\"running\",\"message\":\"已收到任务授权\"}");
                if (task.Get("text") == "会话测试第一轮" || task.Get("text") == "继续上一轮")
                {
                    var followUp = task.Get("text") == "继续上一轮";
                    var context = task.Get("context");
                    if (followUp ? string.IsNullOrEmpty(context) || !context.Contains("会话测试第一轮") || !context.Contains("第一轮已完成。") : !string.IsNullOrEmpty(context))
                    {
                        Environment.ExitCode = 1;
                        return;
                    }
                    output.WriteLine("{\"type\":\"log\",\"message\":\"已执行夹具操作\"}");
                    output.WriteLine(followUp ? "{\"type\":\"reply\",\"message\":\"已根据首轮结果继续。\"}" : "{\"type\":\"reply\",\"message\":\"第一轮已完成。\"}");
                    output.WriteLine("{\"type\":\"status\",\"state\":\"done\",\"message\":\"Brain 已结束任务\"}");
                    return;
                }
                if (DesktopProtocol.Decode(input.ReadLine()).Type != "pause") { Environment.ExitCode = 1; return; }
                output.WriteLine("{\"type\":\"status\",\"state\":\"paused\",\"message\":\"当前任务已暂停\"}");
                if (DesktopProtocol.Decode(input.ReadLine()).Type != "resume") { Environment.ExitCode = 1; return; }
                output.WriteLine("{\"type\":\"status\",\"state\":\"running\",\"message\":\"已继续\"}");
                if (!automatic)
                {
                    output.WriteLine("{\"type\":\"confirm\",\"id\":\"risk-1\",\"message\":\"是否发送夹具消息？\",\"countdown_s\":30}");
                    if (!IsAnswer(input.ReadLine(), "risk-1", false)) { Environment.ExitCode = 1; return; }
                }
                else output.WriteLine("{\"type\":\"log\",\"message\":\"自动操作已执行\"}");
                var stop = DesktopProtocol.Decode(input.ReadLine());
                if (stop != null && stop.Type == "pause")
                {
                    output.WriteLine("{\"type\":\"status\",\"state\":\"paused\",\"message\":\"当前任务已暂停\"}");
                    stop = DesktopProtocol.Decode(input.ReadLine());
                }
                if (stop == null || stop.Type != "stop") { Environment.ExitCode = 1; return; }
                output.WriteLine("{\"type\":\"status\",\"state\":\"stopped\",\"message\":\"已安全停止\"}");
            }
        }

        private static bool IsAnswer(string message, string id, bool approved)
        {
            var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(message);
            return Equals(json["type"], "answer") && Equals(json["id"], id) && Equals(json["approved"], approved);
        }
    }
}
