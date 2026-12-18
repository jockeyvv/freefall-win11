<#
.SYNOPSIS
  安装构建产物，验证当前安装范围中的入口与运行环境，再移除本次验收安装。

.DESCRIPTION
  分别支持普通用户安装和管理员进行的计算机级安装。
  验证应用列表、开始菜单、PATH、实际内置 Brain，并检查卸载后相关入口已经清除。
  安装和卸载日志写入 MSI 所在目录。

.EXAMPLE
  pwsh clients/windows/packaging/check-msi.ps1 -Msi clients/windows/packaging/out/Freefall-0.3.0-x64.msi
#>
param(
  [Parameter(Mandatory = $true)] [string] $Msi,
  # 默认从构建脚本输出的文件名读取版本。
  [string] $Version = "",
  [switch] $CurrentUser
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$Msi = (Resolve-Path -LiteralPath $Msi).Path
$FileName = Split-Path -Leaf $Msi
$CurrentUser = $CurrentUser -or $FileName -like '*-x64-user.msi'
if (-not $Version) {
  if ($FileName -notmatch '^Freefall-(\d+\.\d+\.\d+)-x64(?:-user)?\.msi$') { throw "pass -Version: no version in the file name $Msi" }
  $Version = $Matches[1]
}
$Logs = Split-Path -Parent $Msi
$InstallDir = Join-Path $env:ProgramFiles "Freefall"
$Shortcut = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\Freefall.lnk"
$PathScope = 'Machine'
$LogTag = ''
$UninstallKeys = @(
  "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
  "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
  "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*"
)
if ($CurrentUser) {
  $InstallDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Freefall Desktop'
  $Shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Freefall.lnk'
  $PathScope = 'User'
  $LogTag = '-user'
}
$BinDir = Join-Path $InstallDir 'bin'

function Get-AppsEntry {
  @(Get-ItemProperty -Path $UninstallKeys -ErrorAction SilentlyContinue |
    Where-Object { $_.PSObject.Properties["DisplayName"] -and $_.DisplayName -ceq "Freefall" })
}

function Invoke-Msiexec([string[]] $Arguments) {
  $p = Start-Process -FilePath "msiexec.exe" -ArgumentList $Arguments -Wait -PassThru -WindowStyle Hidden
  # 3010: done, a restart is needed to finish; 1641: done, a restart was started.
  if ($p.ExitCode -notin @(0, 3010, 1641)) { throw "msiexec $($Arguments -join ' ') exited with $($p.ExitCode)" }
}

function Get-PathEntries([string] $Scope) {
  @(([Environment]::GetEnvironmentVariable('Path', $Scope) + '') -split ';' |
    Where-Object { $_ } | ForEach-Object { $_.Trim().Trim('"').TrimEnd('\') })
}

if ((Get-AppsEntry) -or (Test-Path -LiteralPath $InstallDir) -or (Test-Path -LiteralPath $Shortcut)) {
  throw '检测到现有 Freefall 安装或文件，验收需要干净的安装目标'
}
if ((Get-PathEntries 'Machine') -contains $BinDir -or (Get-PathEntries 'User') -contains $BinDir) {
  throw '检测到已有的 Freefall PATH 条目，停止验收以保护原有配置'
}
$MachinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')

# Windows Installer 可能将卸载记录放在不同的注册表位置。使用原生 API 判定真实安装范围。
if (-not ('FreefallMsiProductInfo' -as [type])) {
  Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using System.Text;

public static class FreefallMsiProductInfo {
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoExW(string productCode, string userSid, uint context,
        string property, StringBuilder value, ref uint length);

    public static uint ReadState(string productCode, uint context, StringBuilder value, ref uint length) {
        return MsiGetProductInfoExW(productCode, null, context, "State", value, ref length);
    }
}
'@
}

Write-Host "install"
Invoke-Msiexec @("/i", "`"$Msi`"", "/qn", "/norestart", "/l*v", "`"$(Join-Path $Logs "install$LogTag.log")`"")

try {

  $Entry = @(Get-AppsEntry)
  if ($Entry.Count -ne 1) { throw "Apps and features: expected one Freefall entry, found $($Entry.Count)" }
  $Entry = $Entry[0]
  # MSIINSTALLCONTEXT_USERUNMANAGED 为 2，MSIINSTALLCONTEXT_MACHINE 为 4；空 SID 表示当前用户。
  [uint32] $Context = if ($CurrentUser) { 2 } else { 4 }
  $ProductState = [Text.StringBuilder]::new(8)
  [uint32] $Capacity = $ProductState.Capacity
  $Result = [FreefallMsiProductInfo]::ReadState($Entry.PSChildName, $Context, $ProductState, [ref] $Capacity)
  if ($Result -ne 0 -or $ProductState.ToString() -ne '5') { throw "Windows Installer 未确认所选安装范围中的已安装状态（$Result）" }
  Write-Host "Windows Installer 已确认安装范围 $PathScope"
  if ($Entry.DisplayVersion -ne $Version) { throw "Apps and features: version $($Entry.DisplayVersion), expected $Version" }
  if ($Entry.Publisher -ne "Freefall") { throw "Apps and features: publisher '$($Entry.Publisher)'" }
  if (-not ($Entry.UninstallString -match "MsiExec\.exe")) { throw "Apps and features: no uninstall command ($($Entry.UninstallString))" }
  Write-Host "Apps and features: $($Entry.DisplayName) $($Entry.DisplayVersion)"

  foreach ($f in @("freefall.cmd", "freefall-brain.cmd", "bin\freefall-brain.cmd", "bin\freefall-windows.exe",
      "bin\freefall-desktop.exe", "bin\freefall-desktop.exe.config", "brain\python\python.exe", "LICENSE.txt")) {
    if (-not (Test-Path -LiteralPath (Join-Path $InstallDir $f))) { throw "missing after install: $f" }
  }

  # What a user types in a new CMD window finds both commands on PATH (public
  # #1105: freefall-brain.cmd was only in the install folder, not on PATH). A new
  # terminal reads PATH from the registry; this process still has the old one.
  # 从注册表读取对应范围的 PATH，避免将验证进程继承的旧值视为安装结果。
  if ((Get-PathEntries $PathScope) -notcontains $BinDir) { throw "$PathScope PATH 缺少 $BinDir" }
  if ($CurrentUser -and [Environment]::GetEnvironmentVariable('Path', 'Machine') -cne $MachinePath) { throw '当前用户版修改了系统 PATH' }
  # cmd.exe and where.exe look in the current folder before PATH: run from one
  # with no launcher in it, so only the installed copy can answer (public #1131).
  Push-Location -LiteralPath $env:TEMP
  $OldPath = $env:Path
  $env:Path = [Environment]::GetEnvironmentVariable("Path", "Machine") + ";" + [Environment]::GetEnvironmentVariable("Path", "User")
  try {
    foreach ($Name in @("freefall-brain.cmd", "freefall-windows.exe")) {
      $Found = @(& where.exe $Name 2>$null)
      if ($LASTEXITCODE -ne 0 -or -not $Found) { throw "$Name is not on PATH after install" }
      $Want = Join-Path $BinDir $Name
      if ($Found[0].Trim() -ne $Want) { throw "$Name resolves to '$($Found[0])', expected '$Want'" }
      Write-Host "on PATH: $Name -> $($Found[0])"
    }
    # By name, through the bin\ launcher, to the brain: it answers --help.
    $Help = & cmd.exe /d /c "freefall-brain.cmd --help" | Out-String
    if ($LASTEXITCODE -ne 0 -or $Help -notmatch "usage") { throw "freefall-brain.cmd --help by name failed: $Help" }
    Write-Host "freefall-brain.cmd by name: starts the brain"
  } finally {
    $env:Path = $OldPath
    Pop-Location
  }
  # The launchers keep CRLF line ends (cmd can miss a goto label in LF-only files).
  $Launcher = [IO.File]::ReadAllText((Join-Path $InstallDir "freefall.cmd"))
  if ($Launcher -match "[^\r]`n") { throw "freefall.cmd was installed with LF-only line ends" }

  if (-not (Test-Path -LiteralPath $Shortcut)) { throw "no Start menu entry at $Shortcut" }
  $Link = (New-Object -ComObject WScript.Shell).CreateShortcut($Shortcut)
  $Want = Join-Path $InstallDir "bin\freefall-desktop.exe"
  if ($Link.TargetPath -ne $Want) { throw "the Start menu entry points at '$($Link.TargetPath)', expected '$Want'" }
  Write-Host "Start menu: Freefall -> $($Link.TargetPath)"

  $Python = Join-Path $InstallDir "brain\python\python.exe"
  & $Python -I -B -c "import freefall.cli, pywintypes, win32api, win32con, win32job, mcp.os.win32.utilities; print('installed brain imports')"
  if ($LASTEXITCODE -ne 0) { throw "the installed brain does not import" }

  # 使用独立回环端口，从已安装的 Rust 客户端启动它自己随包携带的 Brain。
  # 连接检查不传任务或屏幕画面，并明确选择无需网络的配置。
  $Listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  try {
    $Listener.Start()
    $Port = $Listener.LocalEndpoint.Port
  } finally {
    $Listener.Stop()
  }
  $Settings = @{ FREEFALL_PROVIDER = 'fake:demo'; FREEFALL_DECIDER = 'local'; FREEFALL_STT = 'off' }
  $Previous = @{}
  foreach ($Name in $Settings.Keys) {
    $Previous[$Name] = [Environment]::GetEnvironmentVariable($Name)
    [Environment]::SetEnvironmentVariable($Name, $Settings[$Name])
  }
  try {
    $Client = Join-Path $BinDir 'freefall-windows.exe'
    $Handshake = & $Client --brain "ws://127.0.0.1:$Port/v1/session" 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $Handshake -notmatch 'brain verified:' -or $Handshake -notmatch 'no screen sent') {
      throw "已安装客户端未能验证内置 Brain 的连接：$Handshake"
    }
    Write-Host '已安装客户端验证了内置 Brain 身份，未发送屏幕画面'
  } finally {
    foreach ($Name in $Previous.Keys) { [Environment]::SetEnvironmentVariable($Name, $Previous[$Name]) }
  }

} finally {
  # 仅卸载本次测试包。在验证途中遇错时也尽量恢复原来的安装状态。
  Write-Host "uninstall"
  Invoke-Msiexec @("/x", "`"$Msi`"", "/qn", "/norestart", "/l*v", "`"$(Join-Path $Logs "uninstall$LogTag.log")`"")
  if (Get-AppsEntry) { throw "Apps and features still lists Freefall after uninstall" }
  if (Test-Path -LiteralPath $Shortcut) { throw "the Start menu entry is still there after uninstall" }
  if (Test-Path -LiteralPath $InstallDir) { throw "$InstallDir is still there after uninstall" }
  if ((Get-PathEntries $PathScope) -contains $BinDir) { throw "$PathScope PATH 在卸载后仍含有 $BinDir" }
  if ($CurrentUser -and [Environment]::GetEnvironmentVariable('Path', 'Machine') -cne $MachinePath) { throw '当前用户版卸载修改了系统 PATH' }
}
Write-Host "install check: PASS"
