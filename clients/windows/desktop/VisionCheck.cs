using System;
using System.Diagnostics;
using System.IO;

namespace Freefall.Desktop
{
    internal static class VisionCheck
    {
        internal static string Run(string spec, string keyName, string key, string endpoint)
        {
            var python = Environment.GetEnvironmentVariable("FREEFALL_PYTHON");
            if (string.IsNullOrEmpty(python))
                python = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\brain\python\python.exe"));
            if (!Path.IsPathRooted(python) || !File.Exists(python)) throw new FileNotFoundException();
            var info = new ProcessStartInfo(python, "-I -B -X utf8 -m freefall.providers.vision_probe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            ModelConnection.Apply(info, spec, keyName, key, endpoint);
            info.EnvironmentVariables["FREEFALL_PROBE_PROVIDER"] = spec ?? string.Empty;
            using (var child = Process.Start(info))
            {
                var output = child.StandardOutput.ReadToEndAsync();
                if (!child.WaitForExit(55000))
                {
                    child.Kill();
                    return "测试超时，请检查网络。";
                }
                var detail = DesktopProtocol.Redact(output.GetAwaiter().GetResult().Trim(), new[] { key });
                if (detail.Length > 300) detail = detail.Substring(0, 300);
                string result;
                switch (child.ExitCode)
                {
                    case 0: return "视觉连接测试通过，模型正确识别了测试图片。";
                    case 10: result = "模型或连接配置无效。"; break;
                    case 11: result = "请求被拒绝，请检查模型是否支持图片识别及所选协议。"; break;
                    case 12: result = "密钥缺失或验证失败，请检查密钥。"; break;
                    case 13: result = "当前账号没有调用权限。"; break;
                    case 14: result = "找不到该模型，请检查模型 ID 和访问权限。"; break;
                    case 15: result = "已达到调用限制，请检查配额和速率。"; break;
                    case 16: result = "模型服务返回异常。"; break;
                    case 17: result = "连接失败或超时，请检查网络。"; break;
                    case 18: result = "接口已连通，但未正确识别测试图。"; break;
                    default: result = "视觉测试未完成，请检查 Brain 安装。"; break;
                }
                return string.IsNullOrWhiteSpace(detail) ? result : result + "\r\n" + detail;
            }
        }
    }
}
