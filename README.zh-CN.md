# Freefall Win11

**开源 Windows 11 桌面操作 Agent**

[English](README.md) · [使用与构建说明](docs/windows-11-usage.zh-CN.md) · [版本与验证记录](docs/windows-11-validation.zh-CN.md) · [MIT 许可证](LICENSE)

当前 Windows 版本为 **0.3.14**。

用自然语言描述任务，Agent 通过视觉模型观察 Windows 桌面，并使用鼠标、键盘与系统接口自动操作应用，核对任务结果。

## 主要功能

- 原生 Windows 11 图形客户端，支持中文指令、常见应用启动和桌面操作。
- 一次授权，全自动执行，或选择逐项确认模式。
- 支持 OpenAI、Anthropic、Gemini、OpenRouter 及本机兼容视觉模型服务。
- 通过 Windows DPAPI 独立加密保存各模型服务的配置与 API 密钥，支持通用图片识别连接测试。
- 支持限定应用观察范围、预演、执行日志、暂停恢复和双 Esc 紧急停止。
- 支持本地加密的多会话历史和连续对话，实际操作时显示桌面提示。
- 提供 Windows 10 兼容采集模式，已在 Windows 11 环境模拟及专项测试，详见[兼容说明](docs/windows-11-usage.zh-CN.md)。

## 快速开始

1. 从 [Releases 下载最新版 Windows x64 MSI](https://github.com/jockeyvv/freefall-win11/releases/latest)，推荐当前用户版。也可根据[构建说明](docs/windows-11-usage.zh-CN.md)从源码构建。
2. 打开 **模型设置**，选择视觉模型服务，填写模型 ID 和密钥，测试连接。
3. 输入任务，选择 **预演** 或 **实际操作**。实际操作可勾选 **一次授权，全自动执行**。
4. 点击 **开始任务**，在客户端查看执行过程和结果。

例如「打开计算器，计算 19 × 23，核对结果」。

## 许可证与项目来源

Freefall Win11 由 [jockeyvv](https://github.com/jockeyvv) 独立维护，基于 MIT 开源项目 [Freefall](https://github.com/walidboulanouar/freefall) 开发。项目保留原始源码、版权声明和 [MIT 许可证](LICENSE)，并提供[原项目文档](README.upstream.md)。
