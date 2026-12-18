using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Freefall.Desktop
{
    internal sealed class DesktopProcess
    {
        private readonly Process child;
        private readonly BlockingCollection<string> input = new BlockingCollection<string>();
        private readonly ManualResetEventSlim inputClosed = new ManualResetEventSlim();
        private readonly Action<string> inputError;

        internal DesktopProcess(string executable, string mode, string provider, string keyName, string key,
            string endpoint, string app, int taskSeconds, Action<string> output, Action<int> completed, Action<string> inputError,
            bool taskAuto = false)
        {
            this.inputError = inputError;
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var args = new List<string> { "--desktop", "--mode", mode };
            if (taskAuto && mode == "drive") args.Add("--task-auto");
            if (!string.IsNullOrEmpty(provider)) args.AddRange(new[] { "--provider", provider });
            if (!string.IsNullOrEmpty(app)) args.AddRange(new[] { "--private", app });
            var seconds = taskSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            args.AddRange(new[] { "--seconds", seconds });
            start.EnvironmentVariables["FREEFALL_MAX_SECONDS"] = seconds;
            if (mode == "drive" && string.IsNullOrEmpty(start.EnvironmentVariables["FREEFALL_MAX_TURNS"]))
                start.EnvironmentVariables["FREEFALL_MAX_TURNS"] = "60";
            start.Arguments = string.Join(" ", args.Select(DesktopProtocol.QuoteArgument));
            using (var current = Process.GetCurrentProcess())
                start.EnvironmentVariables["FREEFALL_DESKTOP_GUI_PID"] = current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(keyName) && !string.IsNullOrEmpty(key)) start.EnvironmentVariables[keyName] = key;
            if (!string.IsNullOrEmpty(provider) && !string.IsNullOrEmpty(endpoint))
            {
                // 使用 Brain 既有端点变量和校验，信息只传给此任务的进程。
                var vendor = provider.Split(new[] { ':' }, 2)[0].ToUpperInvariant().Replace('-', '_');
                start.EnvironmentVariables["FREEFALL_" + vendor + "_BASE_URL"] = endpoint;
            }

            child = new Process { StartInfo = start };
            child.OutputDataReceived += (sender, data) => { if (data.Data != null) output(data.Data); };
            // stderr 也持续排空，避免阻塞。用户诊断由经过协议处理的 error 事件提供。
            child.ErrorDataReceived += (sender, data) => { };
            try { child.Start(); }
            catch { input.Dispose(); child.Dispose(); throw; }
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();

            ThreadPool.QueueUserWorkItem(unused => WriteInput());
            ThreadPool.QueueUserWorkItem(unused =>
            {
                // 等异步输出事件排空，确保最后一条状态和退出信息按顺序进入界面。
                child.WaitForExit();
                var exitCode = child.ExitCode;
                input.CompleteAdding();
                inputClosed.Wait();
                inputClosed.Dispose();
                child.Dispose();
                completed(exitCode);
            });
        }

        internal void Send(string line)
        {
            try { input.Add(line); }
            catch (InvalidOperationException) { } // 子进程已退出，退出事件会更新界面。
        }

        private void WriteInput()
        {
            try
            {
                // 直接使用底层流，明确按无 BOM UTF-8 写入 NDJSON。
                using (var writer = new StreamWriter(child.StandardInput.BaseStream, new UTF8Encoding(false)))
                {
                    writer.AutoFlush = true;
                    foreach (var line in input.GetConsumingEnumerable()) writer.WriteLine(line);
                }
            }
            catch (IOException) { inputError("桌面执行器已关闭命令通道。"); }
            catch (ObjectDisposedException) { inputError("桌面执行器的输入已关闭。"); }
            finally
            {
                input.CompleteAdding();
                inputClosed.Set();
            }
        }
    }
}
