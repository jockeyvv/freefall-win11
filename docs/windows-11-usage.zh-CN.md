# Windows 10 / Windows 11 使用与构建

当前用户 MSI 安装在 `%LOCALAPPDATA%\Programs\Freefall Desktop`，快捷方式和命令搜索路径写入当前用户。计算机级 MSI 安装在 `%ProgramFiles%\Freefall`，安装时需要管理员权限。两种安装包都包含图形客户端、Rust 执行器和 Python Brain。

## Windows 10 兼容说明

从 0.3.14 起，客户端以 .NET Framework 4.7.2 为基础运行时，并在任务日志中显示 Windows 内部版本号和实际采集方式。当前安装包为 x64。

| Windows 版本 | 屏幕采集 | 接管提示 |
| --- | --- | --- |
| Win10 1607 / 1703 / 1709 | 全屏 GDI 兼容采集，需安装 .NET Framework 4.7.2 或更高版本 | 兼容边缘泛光、顶部提示和光标 |
| Win10 1803 / 1809 LTSC 2019（17134 / 17763） | 全屏 GDI 兼容采集；系统自带 .NET Framework 4.7.2；限定应用需要升级系统 | 兼容边缘泛光、顶部提示和光标 |
| Win10 1903 / 1909（18362 / 18363） | 图形捕获和限定应用；不支持 WGC 时使用全屏 GDI 兼容采集 | 兼容边缘泛光、顶部提示和光标 |
| Win10 2004 / 21H2 LTSC 2021 / 22H2 及 Win11 | 图形捕获和限定应用；旧显卡硬件设备失败时尝试软件渲染；全屏可降级为 GDI | 优先排除捕获的边缘泛光、顶部提示和光标；排除失败则使用窄边缘兼容浮层 |

兼容采集仅适用于已授权的全屏范围，要求解锁的交互桌面。窄边缘兼容浮层可能进入采集画面，但鼠标操作可正常穿透；若普通浮层也无法显示，则使用任务栏提示。兼容分支在 Windows 11 环境模拟及专项测试，具体 Win10 实机仍需确认。若出现输入钩子权限错误，请根据新日志所列的窗口进程、权限级别及 Windows 错误检查目标应用的运行权限。

## 准备任务

1. 开始菜单打开 **Freefall**。保持桌面解锁，并让任务工作区可见。Drive 遇到锁屏、UAC 安全桌面或无法观测的高权限窗口时会停止派发输入。
2. 在首页 **任务指令** 中说明目标、应操作的应用和预期结果。可以让模型打开已安装应用。使用开始菜单中的实际名称，遇到同名入口时可给出应用 ID。PowerShell 的 `Get-StartApps` 可列出注册名称与 ID。

   0.3.5 支持通过本地化名称或常见英文名称启动 Windows 计算器、记事本和文件资源管理器，也支持打开明确存在的本地绝对目录。目录启动使用系统文件夹对象，不执行文件或命令。建议在任务中直接给出要访问的完整目录路径，模型会使用打开指令并重新观察实际资源管理器窗口。
3. 点击右上角 **模型设置**，在 **限定应用** 填写进程名，例如 `notepad`，可将共享范围限制到某个已运行应用。客户端绑定当时的进程实例，仅向其窗口派发操作。跨应用任务将此字段留空，默认共享主屏幕。多显示器环境下，请把任务窗口放在主屏幕上。
4. 选择 **实际操作（Drive）**。0.3.7 起，勾选 **一次授权，全自动执行** 后，开始任务时一次授权操作权限、屏幕共享范围和模型接收方。本次任务的所有可确认操作均自动执行，包括风险模型建议确认的操作。取消勾选可使用逐项风险确认。系统硬性拒绝、目标校验、锁屏保护、手动暂停和急停仍然生效。拒绝任务授权后任务结束。

### 可试用的任务

- 记事本已打开时，「将 `你好，Windows 11` 输入当前文档，核对显示内容。请勿保存文件」。
- 「打开飞书，只读取当前可见界面的导航栏目。无需发送消息或切换账号」。
- 「在计算器里计算 `32 × 7`，确认结果，再切换到记事本记录该数字」。

## 模型设置

从右上角打开 **模型设置**，选择 **OpenAI**、**Anthropic**、**Gemini**、**OpenRouter** 或其他列出的服务，然后填写该账号可用的视觉模型 ID。选择 **OpenAI 兼容服务**、**Ollama**、**LM Studio** 或 **vLLM** 时，按需填写服务地址。兼容服务需要支持图像输入与该适配器使用的接口。

选择 **沿用 Freefall 配置** 时，Brain 从用户配置及环境变量读取模型。以下命令使用 Windows PowerShell 启动客户端。

所有可选择的模型服务均支持 **测试图片识别连接**。点击后程序向当前服务发送一张随机生成的纯色图片并检查模型回复，可能产生 API 费用，不采集桌面画面。点击 **保存连接**，客户端使用 Windows DPAPI 将当前服务的模型、端点和密钥加密保存到 `%LOCALAPPDATA%\Freefall Desktop\credential.dat`。各服务独立保存；切换服务会恢复其编辑内容，修改地址会保留密钥。点击 **清除密钥缓存** 将清除当前服务的密钥，保留模型与地址。内部服务可以直接使用 HTTP 或 HTTPS，HTTPS 支持 Windows 已信任的企业证书及自定义 CA 文件设置。

多步骤操作可调整 **任务时限（分钟）**，默认十分钟，范围 1–60 分钟。该时限同时应用于执行器与 Brain。Drive 的图形客户端默认允许最多 60 个规划回合（可通过 `FREEFALL_MAX_TURNS` 显式调整）。操作超时后会停止，期间也可以暂停或紧急停止。

```powershell
$env:FREEFALL_PROVIDER = 'openai:gpt-4o'
# 在当前环境以受信方式准备 OPENAI_API_KEY，再启动程序。
& "$env:LOCALAPPDATA\Programs\Freefall Desktop\bin\freefall-desktop.exe"
```

已有的 `OPENAI_API_KEY`、`ANTHROPIC_API_KEY`、`GEMINI_API_KEY`、`OPENAI_COMPATIBLE_API_KEY` 和 `FREEFALL_<VENDOR>_BASE_URL` 等设置继续适用。模型选择遵循 Brain 已有优先级，同一供应商的显式用户配置可以决定实际模型。图形面板输入的临时密钥仅随本次任务进程传递。

离线体验可将 `FREEFALL_PROVIDER` 设为 `fake:demo`，然后选择 **沿用 Freefall 配置** 和 **预演**。演示模型由固定脚本驱动，实际操作需要可用的视觉模型。

### 使用本机视觉模型

可以使用支持视觉输入的 llama.cpp 本地模型服务。以下 PowerShell 命令假设已自行下载并校验 llama.cpp Windows 可执行文件及兼容的 Qwen3-VL 模型文件，给回环模型服务生成临时密钥，再从同一终端启动当前用户版客户端。

```powershell
$local = (Resolve-Path 'C:\Path\To\qwen3vl').Path
$env:LLAMA_API_KEY = [Guid]::NewGuid().ToString('N')
$env:OPENAI_COMPATIBLE_API_KEY = $env:LLAMA_API_KEY
$server = Start-Process -FilePath "$local\llama-b13418\llama-server.exe" -WindowStyle Hidden -PassThru -ArgumentList @(
  '--model', ('"{0}\Qwen3VL-4B-Instruct-Q4_K_M.gguf"' -f $local),
  '--mmproj', ('"{0}\mmproj-Qwen3VL-4B-Instruct-Q8_0.gguf"' -f $local),
  '--alias', 'qwen3-vl-4b-instruct', '--host', '127.0.0.1', '--port', '8080',
  '--n-gpu-layers', '99', '--ctx-size', '8192', '--parallel', '1',
  '--image-min-tokens', '1024', '--cors-origins', 'localhost', '--no-cors-credentials'
)
& "$env:LOCALAPPDATA\Programs\Freefall Desktop\bin\freefall-desktop.exe"
```

在客户端选 **OpenAI 兼容服务**，模型填写 `qwen3-vl-4b-instruct`，端点填写 `http://127.0.0.1:8080/v1`，密钥字段留空以继承终端环境。用 `Stop-Process -Id $server.Id` 停止本次启动的模型服务。图像采样设置经过测试图的控件定位实测。 [llama.cpp 多模态说明](https://github.com/ggml-org/llama.cpp/blob/b13418/docs/multimodal.md)

## 控制和阅读日志

- 0.3.11 提供会话列表和历史对话，用户消息、模型回复及执行记录通过 Windows DPAPI 加密保存在当前用户的本地存储中。继续同一会话时，任务授权会说明近期消息与回复的共享范围。
- Agent 实际接管电脑时会显示桌面操作提示。可以从控制面板暂停或停止任务，也可连按两次 Esc 紧急停止。
- **暂停** 会停止发送新画面并尝试释放当前持键。自 0.3.6 起，任务执行期间从任务栏恢复控制面板会自动暂停，以便接管、调整或紧急停止。恢复时先刷新画面，暂停前排队的步骤会交由 Brain 重新判断。长时间暂停受 Brain 的观察和任务时限约束。
- 在面板选 **继续** 时，面板先最小化，任务根据新画面继续。若工作窗口已退出，重新打开应用并提交任务。
- 连按两次 `Esc` 或按 **紧急停止** 可结束任务。系统拒绝释放输入时，日志会提示检查键盘或鼠标状态。
- **已预演** 表示生成了执行计划。**系统已接收操作** 表示系统接口接受了输入或启动请求。**已回读核验输入** 表示可访问文本控件的回读与输入匹配。任务状态和模型回复提供进一步的界面验证结果。
- **等待补充信息** 表示模型需要用户继续说明。查看回复后，把新信息写入下一项任务。

## 从源码运行

需要 Windows 11 x64、MSVC C++ 构建工具、Windows SDK、Rust `1.98.1`、Python `3.11` 或更高版本，以及 Windows 自带的 .NET Framework C# 编译器。以下命令从仓库根目录在 PowerShell 运行。

```powershell
uv venv --python 3.12 .venv
uv pip install --python .venv\Scripts\python.exe -e '.[dev]'
cargo +1.98.1 build --locked --manifest-path clients/Cargo.toml -p freefall-windows --bin freefall-windows
& clients/windows/desktop/build.ps1 -OutputPath clients/target/debug/freefall-desktop.exe
$env:FREEFALL_PYTHON = (Resolve-Path .venv\Scripts\python.exe).Path
& clients/target/debug/freefall-desktop.exe
```

## 构建 MSI

准备带 pip 的 x64 Python `3.13`、PowerShell 7、Rust/MSVC 和能够运行 WiX 5.0.2 的 .NET SDK。以下命令使用 PowerShell 构建和检查 MSI。

```powershell
$Python313 = 'C:\Path\To\Python313\python.exe'
pwsh -File clients/windows/packaging/build-msi.ps1 -HostPython $Python313 -Version 0.3.14
& $Python313 scripts/ci/check_msi.py tables clients/windows/packaging/out/Freefall-0.3.14-x64.msi
pwsh -File clients/windows/packaging/build-msi.ps1 -HostPython $Python313 -Version 0.3.14 -CurrentUser
& $Python313 scripts/ci/check_msi.py tables clients/windows/packaging/out/Freefall-0.3.14-x64-user.msi
```

构建脚本校验嵌入式 Python 的归档哈希、签名和依赖锁。安装包位于 `clients/windows/packaging/out/`，项目生成的 GUI、Rust 客户端与最终 MSI 未签名。在无现有 Freefall 安装的环境中，可运行 `clients/windows/packaging/check-msi.ps1 -Msi <安装包绝对路径>` 验证安装、开始菜单条目、内置 Brain 和卸载。验收当前用户版使用普通账户，验收计算机级版本需要管理员权限。

旧安装包或暂存运行时被进程占用时，构建命令可增加 `-OutputSubdirectory release-0.3.14`，在 `out/release-0.3.14/` 内独立构建。
