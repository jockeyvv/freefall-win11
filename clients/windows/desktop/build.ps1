param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) { throw '未找到 Windows 的 .NET Framework C# 编译器。' }

# 将相对路径解析为文件系统路径，保证安装打包从任意目录调用时结果一致。
$absolute = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$null = New-Item -ItemType Directory -Path (Split-Path -Parent $absolute) -Force
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs' | ForEach-Object FullName)
$icon = Join-Path $PSScriptRoot 'freefall.ico'
& $csc /nologo /codepage:65001 /target:winexe /optimize+ /warnaserror+ "/out:$absolute" `
    "/win32icon:$icon" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.Security.dll @sources
if ($LASTEXITCODE -ne 0) { throw "桌面客户端构建失败，退出码 $LASTEXITCODE。" }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'freefall-desktop.exe.config') -Destination "$absolute.config" -Force
Write-Output $absolute
