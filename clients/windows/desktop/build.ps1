param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath,
    [string]$ReferenceAssemblies
)

$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) { throw '未找到 Windows 的 .NET Framework C# 编译器。' }

# 将相对路径解析为文件系统路径，保证安装打包从任意目录调用时结果一致。
$absolute = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$null = New-Item -ItemType Directory -Path (Split-Path -Parent $absolute) -Force
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs' | ForEach-Object FullName)
$icon = Join-Path $PSScriptRoot 'freefall.ico'
# When the .NET Framework 4.7.2 reference pack is available, compile against
# that exact API surface. Win10 1803/1809 ship 4.7.2 rather than 4.8.
if (-not $ReferenceAssemblies) {
    $ReferenceAssemblies = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'
    if (-not (Test-Path -LiteralPath $ReferenceAssemblies -PathType Container)) { $ReferenceAssemblies = $null }
}
$references = @('/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Web.Extensions.dll', '/reference:System.Security.dll')
if ($ReferenceAssemblies) {
    $references = @('/noconfig', '/nostdlib+')
    foreach ($assembly in @('mscorlib.dll','System.dll','System.Core.dll','System.Windows.Forms.dll','System.Drawing.dll','System.Web.Extensions.dll','System.Security.dll')) {
        $reference = Join-Path $ReferenceAssemblies $assembly
        if (-not (Test-Path -LiteralPath $reference -PathType Leaf)) { throw "缺少 .NET 4.7.2 参考程序集：$reference" }
        $references += "/reference:$reference"
    }
}
& $csc /nologo /codepage:65001 /target:winexe /optimize+ /warnaserror+ "/out:$absolute" `
    "/win32icon:$icon" @references @sources
if ($LASTEXITCODE -ne 0) { throw "桌面客户端构建失败，退出码 $LASTEXITCODE。" }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'freefall-desktop.exe.config') -Destination "$absolute.config" -Force
Write-Output $absolute
