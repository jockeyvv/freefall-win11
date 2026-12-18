# Freefall Win11

**An open-source, native Windows 11 desktop agent.**

Windows 11 桌面操作 Agent · 自然语言任务 · 视觉驱动 · 一次授权自动执行

[简体中文](README.zh-CN.md) · [Usage and build guide (中文)](docs/windows-11-usage.zh-CN.md) · [Validation notes (中文)](docs/windows-11-validation.zh-CN.md) · [MIT License](LICENSE)

**Current Windows edition: 0.3.14**

Freefall Win11 lets you describe a desktop task in natural language. It observes the screen, plans each step with a vision model, and operates installed Windows applications using native mouse and keyboard controls.

## Features

| Feature | What you can do |
| --- | --- |
| Desktop automation | Open applications, navigate their interfaces, click, type, and verify visible results. |
| Automatic execution | Authorize a task once and run it automatically, or choose step-by-step confirmation. |
| Vision models | Configure OpenAI, Anthropic, Gemini, OpenRouter, or compatible local model services. |
| Model connections | Independently save provider profiles with Windows DPAPI, configure endpoints, and test image recognition. |
| Screen scope | Share the primary screen or restrict observations and actions to a particular application. |
| Native desktop client | Start, pause, resume, or stop tasks from the Windows control panel. Double Esc provides an emergency stop. |
| Conversation history | Continue previous conversations with encrypted local history and clearly scoped recent context. |
| Operation indicator | See when the Agent is actively controlling the desktop. |
| Windows compatibility | Windows 11 and legacy Windows 10 capture paths. Windows 10 compatibility is simulated and tested on Windows 11; see the [compatibility notes](docs/windows-11-usage.zh-CN.md). |

## Getting started

1. [Download the recommended per-user Windows x64 MSI](https://github.com/jockeyvv/freefall-win11/releases/latest) from Releases and install it. You can also build from source using the [build guide](docs/windows-11-usage.zh-CN.md).
2. Open **Model settings (模型设置)**, enter your vision model ID and API key, and test the connection.
3. Enter a task in natural language and choose preview or live execution. For live operation, select your preferred authorization mode.
4. Start the task. The desktop client displays progress and verification messages.

Try a simple task in Chinese or English, such as "Open Calculator, calculate 19 × 23, and verify the result."

## Build from source

The Windows client requires Windows 11 x64, Python 3.11+, Rust/MSVC build tools, and the Windows SDK. From the repository root in PowerShell:

```powershell
uv venv --python 3.12 .venv
uv pip install --python .venv\Scripts\python.exe -e '.[dev]'
cargo +1.98.1 build --locked --manifest-path clients/Cargo.toml -p freefall-windows --bin freefall-windows
& clients/windows/desktop/build.ps1 -OutputPath clients/target/debug/freefall-desktop.exe
$env:FREEFALL_PYTHON = (Resolve-Path .venv\Scripts\python.exe).Path
& clients/target/debug/freefall-desktop.exe
```

For MSI packaging, prerequisites, model configuration, and troubleshooting, see the [Windows 11 usage and build guide](docs/windows-11-usage.zh-CN.md).

## Source layout

- `clients/windows/desktop/` — native Windows graphical client.
- `clients/windows/src/` — Rust desktop execution and screen capture.
- `clients/windows/packaging/` — Windows MSI packaging.
- `src/freefall/` — Python planning, model adapters, and agent runtime.
- `clients/core/` and `protocol/` — shared runtime and protocol definitions.
- `tests/` — regression and integration tests.

## Acknowledgments and license

Freefall Win11 is independently maintained by [jockeyvv](https://github.com/jockeyvv) and incorporates code from [walidboulanouar/freefall](https://github.com/walidboulanouar/freefall). The upstream source and original copyright notice are preserved under the [MIT License](LICENSE). The [upstream README](README.upstream.md) documents the original cross-platform project.
