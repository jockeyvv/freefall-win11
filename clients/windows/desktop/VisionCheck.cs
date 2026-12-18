using System;
using System.Diagnostics;
using System.IO;

namespace Freefall.Desktop
{
    internal static class VisionCheck
    {
        internal static string Run(string model, string key)
        {
            var python = Environment.GetEnvironmentVariable("FREEFALL_PYTHON");
            if (string.IsNullOrEmpty(python))
                python = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\brain\python\python.exe"));
            if (!Path.IsPathRooted(python) || !File.Exists(python)) throw new FileNotFoundException();
            var info = new ProcessStartInfo(python, "-I -m freefall.providers.vision_probe")
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            info.EnvironmentVariables["OPENAI_API_KEY"] = key;
            info.EnvironmentVariables["FREEFALL_PROBE_MODEL"] = model;
            using (var child = Process.Start(info))
            {
                if (!child.WaitForExit(55000))
                {
                    child.Kill();
                    return "测试超时，请检查网络。";
                }
                switch (child.ExitCode)
                {
                    case 0: return "OpenAI 视觉测试通过，模型正确识别了测试图片。";
                    case 11: return "请求被拒绝，请检查模型是否支持图像和 Responses API。";
                    case 12: return "密钥验证失败，请重新填写。";
                    case 13: return "当前账号没有调用权限。";
                    case 14: return "找不到该模型，请检查模型 ID 和访问权限。";
                    case 15: return "已达到调用限制，请检查配额和速率。";
                    case 16: return "模型服务返回异常，请稍后重试。";
                    case 17: return "连接失败或超时，请检查网络。";
                    case 18: return "接口已连通，但未正确识别测试图。";
                    default: return "视觉测试未完成，请检查 Brain 安装。";
                }
            }
        }
    }
}
