param([string]$OutputRoot = (Join-Path $PSScriptRoot '..\..\..\..\.build-tools\desktop-smoke'))

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'verify.ps1') -OutputRoot $OutputRoot
$folder = (Resolve-Path -LiteralPath $OutputRoot).Path
$desktop = Join-Path $folder 'freefall-desktop.exe'
& (Join-Path $PSScriptRoot '..\build.ps1') -OutputPath $desktop
$fixture = Join-Path $folder 'verify-desktop.exe'
Copy-Item -LiteralPath $fixture -Destination (Join-Path $folder 'freefall-windows.exe') -Force
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TestWindows {
  [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
  [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wparam, string lparam);
  [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
  [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
  [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
  [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

  public static void Activate(IntPtr hwnd) {
    SetForegroundWindow(hwnd);
    if (GetForegroundWindow() == hwnd) return;
    // Windows can reject SetForegroundWindow from a background test runner.
    // Bring only the test window forward, and click its title bar only when
    // the physical hit test still identifies that exact window.
    const uint flags = 0x0010 | 0x0001 | 0x0002 | 0x0040;
    bool wasTopmost = (GetWindowLongW(hwnd, -20) & 8) != 0;
    Point original;
    if (!GetCursorPos(out original)) return;
    if (!SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, flags)) return;
    try {
      Rect rect;
      if (!GetWindowRect(hwnd, out rect)) return;
      Point point = new Point { X = (rect.Left + rect.Right) / 2, Y = rect.Top + 15 };
      if (GetAncestor(WindowFromPoint(point), 2) != hwnd || !SetCursorPos(point.X, point.Y)) return;
      Point actual;
      if (!GetCursorPos(out actual) || actual.X != point.X || actual.Y != point.Y || GetAncestor(WindowFromPoint(actual), 2) != hwnd) return;
      mouse_event(2, 0, 0, 0, UIntPtr.Zero);
      mouse_event(4, 0, 0, 0, UIntPtr.Zero);
    } finally {
      SetCursorPos(original.X, original.Y);
      if (!wasTopmost) SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, flags);
    }
  }
}
'@

function Wait-For([string]$Description, [scriptblock]$Probe) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 120
    } while ($deadline.Elapsed.TotalSeconds -lt 10)
    throw "等待超时：$Description"
}

function Find-Uia($Root, [string]$Name, [bool]$TopLevel = $false) {
    $scope = if ($TopLevel) { [Windows.Automation.TreeScope]::Children } else { [Windows.Automation.TreeScope]::Descendants }
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $Root.FindFirst($scope, $condition)
}

function Invoke-Button($Root, [string]$Name) {
    $button = Wait-For "按钮 $Name" { Find-Uia $Root $Name }
    # 某些受限会话将 WinForms 子控件统一呈现为 Pane，用该 HWND 的原生按钮消息发起同一点击。
    if (![TestWindows]::PostMessage([IntPtr]$button.Current.NativeWindowHandle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw "按钮不可达：$Name"
    }
}

function Confirm-Window([string]$Title, [string]$Choice) {
    $dialog = Wait-For $Title { Find-Uia ([Windows.Automation.AutomationElement]::RootElement) $Title $true }
    if ($dialog.Current.ProcessId -ne $app.Id) { throw '检测到其他程序的同名窗口。' }
    [TestWindows]::Activate([IntPtr]$dialog.Current.NativeWindowHandle)
    Invoke-Button $dialog $Choice
    $null = Wait-For "$Title 关闭" { !(Find-Uia ([Windows.Automation.AutomationElement]::RootElement) $Title $true) }
}

# 冒烟仅操作构建出的面板和用于检查前台恢复的窗口夹具。
$previous = $env:FREEFALL_DESKTOP_SMOKE
$env:FREEFALL_DESKTOP_SMOKE = '1'
$target = $app = $null
try {
    $target = Start-Process -FilePath $fixture -ArgumentList '--test-window' -WindowStyle Normal -PassThru
    $targetHandle = Wait-For '工作窗口夹具' { $target.Refresh(); if ($target.MainWindowHandle -ne [IntPtr]::Zero) { $target.MainWindowHandle } }
    [TestWindows]::Activate($targetHandle)
    $null = Wait-For '工作窗口在前台' { [TestWindows]::GetForegroundWindow() -eq $targetHandle }
    $app = Start-Process -FilePath $desktop -WindowStyle Normal -PassThru
    $panelHandle = Wait-For '桌面客户端窗口' { $app.Refresh(); if ($app.MainWindowHandle -ne [IntPtr]::Zero) { $app.MainWindowHandle } }
    $panel = [Windows.Automation.AutomationElement]::FromHandle($panelHandle)
    $task = Wait-For '任务指令输入框' {
        $children = $panel.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
        $edits = @($children | Where-Object { $_.Current.ClassName -like '*.EDIT.*' -or $_.Current.ControlType -eq [Windows.Automation.ControlType]::Edit })
        $named = $edits | Where-Object { $_.Current.Name -eq '任务指令' } | Select-Object -First 1
        if ($named) { $named } else {
            $multiline = @($edits | Where-Object { !$_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Height -ge 45 -and $_.Current.BoundingRectangle.Width -ge 350 })
            if ($multiline.Count -eq 1) { $multiline[0] }
        }
    }
    $null = [TestWindows]::SendMessage([IntPtr]$task.Current.NativeWindowHandle, 0x000C, [IntPtr]::Zero, '在工作窗口中执行安全的界面验收')
    $mode = Wait-For '操作模式下拉框' {
        $named = Find-Uia $panel '操作模式'
        if ($named) { $named } else { Find-Uia $panel '预演（Dry-run）' }
    }
    $null = [TestWindows]::SendMessage([IntPtr]$mode.Current.NativeWindowHandle, 0x014E, [IntPtr]1, $null)
    [TestWindows]::Activate($panelHandle)
    $null = Wait-For '面板在前台' { [TestWindows]::GetForegroundWindow() -eq $panelHandle }
    Invoke-Button $panel '开始任务'
    Confirm-Window '授权本次全自动任务' '允许'
    $null = Wait-For '屏幕授权关闭后恢复工作窗口' { [TestWindows]::GetForegroundWindow() -eq $targetHandle }
    $null = [TestWindows]::ShowWindow($panelHandle, 9)
    [TestWindows]::Activate($panelHandle)
    $null = Wait-For '恢复面板后自动暂停' { Find-Uia $panel '继续' }
    Invoke-Button $panel '继续'
    # 继续会最小化面板，恢复后再从面板触发急停。
    $null = Wait-For '继续后面板已最小化' { [TestWindows]::IsIconic($panelHandle) }
    $null = [TestWindows]::ShowWindow($panelHandle, 9)
    [TestWindows]::Activate($panelHandle)
    $panel = [Windows.Automation.AutomationElement]::FromHandle($panelHandle)
    Invoke-Button $panel '紧急停止'
    $null = Wait-For '安全停止状态' { Find-Uia $panel '已停止' }
    Write-Output '通过：真实图形客户端处理合并授权、恢复工作窗口、自动暂停、继续和紧急停止。任务子进程使用测试协议夹具。'
} finally {
    $env:FREEFALL_DESKTOP_SMOKE = $previous
    foreach ($process in @($app, $target)) {
        if ($process -and !$process.HasExited) { $null = $process.CloseMainWindow(); $null = $process.WaitForExit(5000) }
    }
}
