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
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
  [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

  public static IntPtr FindIndicator(string title) { return FindWindow(null, title); }

  public static bool ClickThroughIndicator(IntPtr hwnd, int owner) {
    uint pid;
    GetWindowThreadProcessId(hwnd, out pid);
    const int required = 0x08000000 | 0x00080000 | 0x00000080 | 0x00000020 | 0x00000008;
    return pid == owner && IsWindowVisible(hwnd) && (GetWindowLongW(hwnd, -20) & required) == required;
  }
  public static bool SafeIndicator(IntPtr hwnd, int owner) {
    uint affinity;
    return ClickThroughIndicator(hwnd,owner) && GetWindowDisplayAffinity(hwnd, out affinity) && affinity == 0x11;
  }
  public static bool NarrowIndicator(IntPtr hwnd) {
    Rect rect;
    return GetWindowRect(hwnd,out rect) && Math.Min(rect.Right-rect.Left,rect.Bottom-rect.Top) <= 160;
  }
  public static bool PointerPassesThrough(IntPtr target, IntPtr marker) {
    Rect rect;
    if (!GetWindowRect(target, out rect)) return false;
    var p = new Point { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 };
    if (!SetCursorPos(p.X, p.Y)) { Console.WriteLine("SetCursorPos failed"); return false; }
    System.Threading.Thread.Sleep(250);
    Rect markerRect;
    bool shown = GetWindowRect(marker, out markerRect);
    var hit = GetAncestor(WindowFromPoint(p), 2);
    var ringHit = GetAncestor(WindowFromPoint(new Point { X = p.X + 9, Y = p.Y }), 2);
    if (!shown || markerRect.Left != p.X - 24 || markerRect.Top != p.Y - 24 || hit != target || ringHit != target) {
      Point cursor;
      GetCursorPos(out cursor);
      Console.WriteLine("Pointer probe target={0} at {1},{2}; cursor={3},{4}; marker={5} at {6},{7}; hit={8}, ringHit={9}", target,p.X,p.Y,cursor.X,cursor.Y,shown,markerRect.Left,markerRect.Top,hit,ringHit);
      return false;
    }
    return true;
  }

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
$previousConversations = $env:FREEFALL_DESKTOP_TEST_CONVERSATIONS
$env:FREEFALL_DESKTOP_SMOKE = '1'
$env:FREEFALL_DESKTOP_TEST_CONVERSATIONS = Join-Path $folder ('conversations-' + [Guid]::NewGuid().ToString('N'))
$target = $app = $compatible = $null
try {
    $target = Start-Process -FilePath $fixture -ArgumentList '--test-window' -WindowStyle Normal -PassThru
    $targetHandle = Wait-For '工作窗口夹具' { $target.Refresh(); if ($target.MainWindowHandle -ne [IntPtr]::Zero) { $target.MainWindowHandle } }
    [TestWindows]::Activate($targetHandle)
    $null = Wait-For '工作窗口在前台' { [TestWindows]::GetForegroundWindow() -eq $targetHandle }
    $app = Start-Process -FilePath $desktop -WindowStyle Normal -PassThru
    $panelHandle = Wait-For '桌面客户端窗口' { $app.Refresh(); if ($app.MainWindowHandle -ne [IntPtr]::Zero) { $app.MainWindowHandle } }
    $panel = [Windows.Automation.AutomationElement]::FromHandle($panelHandle)
    $null = Wait-For '启动时保留欢迎首页' { Find-Uia $panel '桌面操作 Agent' }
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
    $edge = Wait-For '接管边缘及提示显示' { $h = [TestWindows]::FindIndicator('Freefall Agent 正在操作电脑'); if ([TestWindows]::SafeIndicator($h, $app.Id)) { $h } }
    $glow = Wait-For '窄边缘泛光显示' { $h = [TestWindows]::FindIndicator('Freefall Agent 边缘泛光'); if ([TestWindows]::SafeIndicator($h, $app.Id) -and [TestWindows]::NarrowIndicator($h)) { $h } }
    $marker = Wait-For '接管光标显示' { $h = [TestWindows]::FindIndicator('Freefall Agent 光标'); if ([TestWindows]::SafeIndicator($h, $app.Id)) { $h } }
    if ([TestWindows]::GetForegroundWindow() -ne $targetHandle -or ![TestWindows]::PointerPassesThrough($targetHandle, $marker)) { throw '接管提示遮挡目标或改变前台焦点。' }
    $null = [TestWindows]::ShowWindow($panelHandle, 9)
    [TestWindows]::Activate($panelHandle)
    $null = Wait-For '恢复面板后自动暂停' { Find-Uia $panel '继续' }
    $null = Wait-For '暂停后接管提示消失' { ![TestWindows]::IsWindowVisible($edge) -and ![TestWindows]::IsWindowVisible($marker) }
    Invoke-Button $panel '继续'
    # 继续会最小化面板，恢复后再从面板触发急停。
    $null = Wait-For '继续后面板已最小化' { [TestWindows]::IsIconic($panelHandle) }
    $edge = Wait-For '继续后接管提示恢复' { $h = [TestWindows]::FindIndicator('Freefall Agent 正在操作电脑'); if ([TestWindows]::SafeIndicator($h, $app.Id)) { $h } }
    $null = [TestWindows]::ShowWindow($panelHandle, 9)
    [TestWindows]::Activate($panelHandle)
    $panel = [Windows.Automation.AutomationElement]::FromHandle($panelHandle)
    Invoke-Button $panel '紧急停止'
    $null = Wait-For '安全停止状态' { Find-Uia $panel '已停止' }
    $null = Wait-For '停止后所有接管提示消失' { ![TestWindows]::IsWindowVisible($edge) -and [TestWindows]::FindIndicator('Freefall Agent 光标') -eq [IntPtr]::Zero }
    Write-Output '通过：接管提示和光标不抢焦点、鼠标可穿透、从屏幕捕获排除，暂停/继续/停止时正确清理。'
    Write-Output '通过：真实图形客户端处理合并授权、恢复工作窗口、自动暂停、继续和紧急停止。任务子进程使用测试协议夹具。'

    # 新建会话执行第一轮，再在原会话发送后续任务。
    Invoke-Button $panel '＋ 新会话'
    $null = Wait-For '新建会话返回首页' { Find-Uia $panel '桌面操作 Agent' }
    $null = [TestWindows]::SendMessage([IntPtr]$task.Current.NativeWindowHandle, 0x000C, [IntPtr]::Zero, '会话测试第一轮')
    Invoke-Button $panel '开始任务'
    Confirm-Window '授权本次全自动任务' '允许'
    $null = Wait-For '第一轮完成' { Find-Uia $panel '任务会话结束' }
    $null = [TestWindows]::SendMessage([IntPtr]$task.Current.NativeWindowHandle, 0x000C, [IntPtr]::Zero, '继续上一轮')
    Invoke-Button $panel '发送'
    Confirm-Window '授权本次全自动任务' '允许'
    $null = Wait-For '第二轮完成' { Find-Uia $panel '任务会话结束' }
    $null = Wait-For '正常完成后接管提示消失' { [TestWindows]::FindIndicator('Freefall Agent 正在操作电脑') -eq [IntPtr]::Zero -and [TestWindows]::FindIndicator('Freefall Agent 光标') -eq [IntPtr]::Zero }
    Invoke-Button $panel '收起列表'
    $null = Wait-For '会话列表已收起' { Find-Uia $panel '任务列表' }
    Invoke-Button $panel '任务列表'
    $null = Wait-For '会话列表已展开' { Find-Uia $panel '收起列表' }
    $logo = Wait-For 'Freefall Logo' {
        $named = Find-Uia $panel 'Freefall 返回首页'
        if ($named) { $named } else {
            $panel.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition) |
                Where-Object { $_.Current.Name -eq 'Freefall' -and ($_.Current.ControlType -eq [Windows.Automation.ControlType]::Button -or $_.Current.ClassName -like '*.BUTTON.*') } |
                Select-Object -First 1
        }
    }
    if (![TestWindows]::PostMessage([IntPtr]$logo.Current.NativeWindowHandle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'Logo 不可达' }
    $null = Wait-For 'Logo 返回首页' { Find-Uia $panel '桌面操作 Agent' }
    Invoke-Button $panel '任务列表'
    $null = Wait-For '从首页打开历史会话' { Find-Uia $panel '发送' }
    & $fixture '--verify-conversations' $env:FREEFALL_DESKTOP_TEST_CONVERSATIONS
    if ($LASTEXITCODE -ne 0) { throw '会话保存验收失败。' }
    $compatible = Start-Process -FilePath $fixture -ArgumentList '--test-compatible-indicator' -WindowStyle Normal -PassThru
    $compatHandle = Wait-For '旧 Windows 提示窗口夹具' { $compatible.Refresh(); if ($compatible.MainWindowHandle -ne [IntPtr]::Zero) { $compatible.MainWindowHandle } }
    $compatBanner = Wait-For '旧 Windows 顶部提示' { $h = [TestWindows]::FindIndicator('Freefall Agent 正在操作电脑'); if ([TestWindows]::ClickThroughIndicator($h, $compatible.Id) -and [TestWindows]::NarrowIndicator($h)) { $h } }
    $compatEdge = Wait-For '旧 Windows 泛光' { $h = [TestWindows]::FindIndicator('Freefall Agent 边缘泛光'); if ([TestWindows]::ClickThroughIndicator($h, $compatible.Id) -and [TestWindows]::NarrowIndicator($h)) { $h } }
    $compatPointer = Wait-For '旧 Windows 光标' { $h = [TestWindows]::FindIndicator('Freefall Agent 光标'); if ([TestWindows]::ClickThroughIndicator($h, $compatible.Id)) { $h } }
    [TestWindows]::Activate($compatHandle)
    $null = Wait-For '兼容提示不抢占前台' { [TestWindows]::GetForegroundWindow() -eq $compatHandle }
    if (![TestWindows]::PointerPassesThrough($compatHandle,$compatPointer)) { throw '兼容接管光标遮挡目标' }
    $null = $compatible.CloseMainWindow(); if(!$compatible.WaitForExit(5000)) { throw '兼容提示关闭失败' }
    $null = Wait-For '兼容泛光清理' { ![TestWindows]::IsWindowVisible($compatBanner) -and ![TestWindows]::IsWindowVisible($compatEdge) -and ![TestWindows]::IsWindowVisible($compatPointer) }
    Write-Output '通过：模拟旧版 Win10 捕获排除不可用，顶部提示、窄边缘泛光及光标仍显示，鼠标可穿透并在关闭时清理。'
} finally {
    $env:FREEFALL_DESKTOP_SMOKE = $previous
    $env:FREEFALL_DESKTOP_TEST_CONVERSATIONS = $previousConversations
    foreach ($process in @($compatible, $app, $target)) {
        if ($process -and !$process.HasExited) { $null = $process.CloseMainWindow(); $null = $process.WaitForExit(5000) }
    }
}
