param([string]$OutputRoot = (Join-Path $PSScriptRoot '..\..\..\..\.build-tools\desktop-tests'))

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$null = New-Item -ItemType Directory -Path $OutputRoot -Force
$exe = Join-Path (Resolve-Path -LiteralPath $OutputRoot) 'verify-desktop.exe'
$sources = @(Get-ChildItem -LiteralPath $desktop -File -Filter '*.cs' | ForEach-Object FullName)
if ($sources.Count -eq 0) { throw '图形客户端尚未实现，无法验证进程协议和授权期限。' }
& $compiler /nologo /codepage:65001 /target:exe /main:Freefall.Desktop.Tests "/out:$exe" `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.Security.dll `
    @sources (Join-Path $PSScriptRoot 'Tests.cs')
if ($LASTEXITCODE -ne 0) { throw "编译桌面测试失败，退出码 $LASTEXITCODE。" }
& $exe
if ($LASTEXITCODE -ne 0) { throw "桌面测试失败，退出码 $LASTEXITCODE。" }
