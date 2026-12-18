//! Input. Background mode: window messages posted to the bound target only
//! (the window under the point, or the target's focused window), checked
//! against the target's pid and start time; the pointer never moves.
//! Drive mode: SendInput records tagged with EVENT_TAG in dwExtraInfo,
//! refused while the user holds a modifier (keys the agent holds aside), kept
//! on the target's window in Private mode; what the agent holds is tracked
//! and released (`keys::drive_guarded`, `Input::release_all`).

use std::sync::Arc;
use std::sync::atomic::AtomicBool;
use std::time::{Duration, Instant};

use freefall_client_core::backend::Input;
use freefall_client_core::plan::{Held, PlannedEvent};
use freefall_client_core::privacy::TargetBinding;
use freefall_client_core::protocol::Mode;
use windows::Win32::Foundation::{HWND, LPARAM, POINT, WPARAM};
use windows::Win32::Graphics::Gdi::ScreenToClient;
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
use windows::Win32::UI::Accessibility::{
    CUIAutomation, IUIAutomation, IUIAutomationElement, IUIAutomationTextPattern, IUIAutomationValuePattern,
    UIA_TextPatternId, UIA_ValuePatternId,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    GetAsyncKeyState, GetKeyboardLayout, HKL, INPUT, INPUT_0, INPUT_KEYBOARD, INPUT_MOUSE, KEYBD_EVENT_FLAGS,
    KEYBDINPUT, MAPVK_VK_TO_VSC, MOUSE_EVENT_FLAGS, MOUSEINPUT, MapVirtualKeyW, SendInput, VIRTUAL_KEY, VkKeyScanExW,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GUITHREADINFO, GetCursorPos, GetForegroundWindow, GetGUIThreadInfo, GetSystemMetrics, GetWindowThreadProcessId,
    PostMessageW, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN, SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN, WindowFromPoint,
};

use super::{apps, ensure_action_allowed, monitor, probe};
use crate::background::{self, Msg};
use crate::keys::{self, DriveBoundary, EXTRA_INFO, Record};
use crate::winlist;

/// Holds what the agent holds down in drive mode, so the modifier guard
/// skips it and `release_all` lets go of it.
#[derive(Default)]
pub struct WinInput {
    held: Held,
    inhibit: Arc<AtomicBool>,
    /// The layout the keys in `held` went down with (public #1561).
    held_layout: keys::HeldLayout<HKL>,
    /// 首次需要验证文本写入时才创建 UI Automation 客户端。
    uia: Option<IUIAutomation>,
}

const MAX_ANCESTOR_DEPTH: usize = 40;

#[derive(Clone, Copy)]
enum TextSource {
    TextPattern,
    ValuePattern,
}

struct Readback {
    element: IUIAutomationElement,
    source: TextSource,
    before: keys::FieldSnapshot,
}

/// 检查当前元素及其同进程祖先。任何一层无法确定安全属性时都禁止读取文本。
fn is_password_or_under(uia: &IUIAutomation, el: &IUIAutomationElement, pid: u32) -> bool {
    // 安全性：通过当前线程初始化的 UIA 查询有效元素，不调用设置类操作。
    unsafe {
        if el.CurrentIsPassword().map(|b| b.as_bool()).unwrap_or(true) {
            return true;
        }
        let Ok(walker) = uia.RawViewWalker() else {
            return true;
        };
        let mut cur = el.clone();
        for _ in 0..MAX_ANCESTOR_DEPTH {
            let Ok(parent) = walker.GetParentElement(&cur) else {
                return true;
            };
            let Ok(parent_pid) = parent.CurrentProcessId() else {
                return true;
            };
            if parent_pid as u32 != pid {
                return false;
            }
            if parent.CurrentIsPassword().map(|b| b.as_bool()).unwrap_or(true) {
                return true;
            }
            cur = parent;
        }
        true // 无法在可检查范围内证明祖先链安全时，禁止读回。
    }
}

fn read_text_pattern(tp: &IUIAutomationTextPattern) -> Option<(String, Option<String>)> {
    let cap = (keys::MAX_READBACK_CHARS + 1) as i32;
    // 安全性：只读取已经判定为非密码控件的 TextPattern。
    unsafe {
        let doc = tp.DocumentRange().ok()?.GetText(cap).ok()?.to_string();
        if doc.chars().count() > keys::MAX_READBACK_CHARS {
            return None;
        }
        let selection = match tp.GetSelection() {
            Ok(arr) if arr.Length().ok() == Some(1) => {
                let sel = arr.GetElement(0).ok()?.GetText(cap).ok()?.to_string();
                if sel.chars().count() > keys::MAX_READBACK_CHARS {
                    return None;
                }
                Some(sel)
            }
            _ => None,
        };
        Some((doc, selection))
    }
}

fn read_value_pattern(el: &IUIAutomationElement) -> Option<String> {
    // 安全性：只读取已经判定为非密码控件的 ValuePattern。
    unsafe {
        let vp = el
            .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
            .ok()?;
        let val = vp.CurrentValue().ok()?.to_string();
        (val.chars().count() <= keys::MAX_READBACK_CHARS).then_some(val)
    }
}

impl Readback {
    fn read_after(&self, uia: &IUIAutomation, target: Option<TargetBinding>) -> Option<String> {
        // 安全性：读回前重新检查原控件仍有焦点且仍满足进程和密码边界。
        unsafe {
            let focused = uia.GetFocusedElement().ok()?;
            if !uia.CompareElements(&self.element, &focused).ok()?.as_bool() {
                return None;
            }
            let pid = self.element.CurrentProcessId().ok()? as u32;
            if let Some(t) = target
                && (pid != t.pid || probe::start_time(pid) != Some(t.start_time))
            {
                return None;
            }
            if is_password_or_under(uia, &self.element, pid) {
                return None;
            }
        }
        match self.source {
            TextSource::TextPattern => {
                // 安全性：使用上方复核过的同一元素重新读取文本模式。
                let tp = unsafe {
                    self.element
                        .GetCurrentPatternAs::<IUIAutomationTextPattern>(UIA_TextPatternId)
                }
                .ok()?;
                read_text_pattern(&tp).map(|(text, _)| text)
            }
            TextSource::ValuePattern => read_value_pattern(&self.element),
        }
    }
}

fn err(what: &'static str) -> impl Fn(windows::core::Error) -> String {
    move |e| format!("input: {what}: {e}")
}

/// The window is the bound instance's (same pid, same start time).
fn owned_by(h: HWND, target: TargetBinding) -> bool {
    // Store 应用的外层窗口可能由 ApplicationFrameHost 绘制，实际目标仍按应用实例判断。
    !h.0.is_null() && probe::owner_of(h).0 == target.pid && probe::start_time(target.pid) == Some(target.start_time)
}

/// The target's control that takes keys: the thread's focus window; when
/// that is null (the app is in the background, so Windows reports no
/// focus), the caret's window, then the thread's active window, then the
/// topmost window. Each candidate must belong to the target.
fn focus_window(target: TargetBinding) -> Result<HWND, String> {
    let windows = probe::windows();
    let top = winlist::paint_order(&windows, target)
        .last()
        .map(|(h, _)| probe::hwnd(*h))
        .ok_or("off_target_window")?;
    // A Store app's input thread is its CoreWindow's, not the frame host's.
    let top = probe::hwnd(probe::owner_of(top).1);
    // SAFETY: plain queries on a window of the target.
    unsafe {
        let thread = GetWindowThreadProcessId(top, None);
        let mut gui = GUITHREADINFO {
            cbSize: size_of::<GUITHREADINFO>() as u32,
            ..Default::default()
        };
        let candidates = if GetGUIThreadInfo(thread, &mut gui).is_ok() {
            [gui.hwndFocus, gui.hwndCaret, gui.hwndActive].map(|h| h.0 as isize)
        } else {
            [0; 3]
        };
        let h = probe::hwnd(winlist::first_window(&candidates, top.0 as isize));
        if !owned_by(h, target) {
            return Err("off_target_window".into());
        }
        Ok(h)
    }
}

fn post(h: HWND, msg: u32, wparam: usize, lparam: isize) -> Result<(), String> {
    // SAFETY: PostMessageW copies the values; the window was checked to be the target's.
    unsafe { PostMessageW(Some(h), msg, WPARAM(wparam), LPARAM(lparam)) }.map_err(err("post"))
}

fn background(events: &[PlannedEvent], target: TargetBinding, inhibit: &AtomicBool) -> Result<&'static str, String> {
    let msgs = background::messages(events)?;
    let mut focus: Option<HWND> = None;
    for m in msgs {
        ensure_action_allowed(inhibit)?;
        match m {
            Msg::Mouse { msg, x, y, wparam } => {
                let screen = POINT {
                    x: x.floor() as i32,
                    y: y.floor() as i32,
                };
                // SAFETY: plain queries; the result is checked before use.
                let h = unsafe { WindowFromPoint(screen) };
                if !owned_by(h, target) {
                    return Err("off_target_window".into());
                }
                monitor::ensure_window_observable(h)?;
                let mut client = screen;
                // SAFETY: valid window and out pointer.
                unsafe {
                    let _ = ScreenToClient(h, &mut client);
                }
                post(h, msg, wparam, background::point_lparam(client.x, client.y))?;
            }
            Msg::Wheel { msg, x, y, delta } => {
                let screen = POINT {
                    x: x.floor() as i32,
                    y: y.floor() as i32,
                };
                // SAFETY: as above.
                let h = unsafe { WindowFromPoint(screen) };
                if !owned_by(h, target) {
                    return Err("off_target_window".into());
                }
                monitor::ensure_window_observable(h)?;
                post(
                    h,
                    msg,
                    ((delta as u16) as usize) << 16,
                    background::point_lparam(screen.x, screen.y),
                )?;
            }
            Msg::Key { msg, vk } => {
                let h = match focus {
                    Some(h) => h,
                    None => *focus.insert(focus_window(target)?),
                };
                if !owned_by(h, target) {
                    return Err("off_target_window".into());
                }
                monitor::ensure_window_observable(h)?;
                // SAFETY: a pure mapping call.
                let scan = unsafe { MapVirtualKeyW(vk as u32, MAPVK_VK_TO_VSC) };
                let extended = keys::EXTENDED_VKS.contains(&vk);
                post(h, msg, vk as usize, background::key_lparam(msg, scan, extended))?;
            }
            Msg::Char { unit } => {
                let h = match focus {
                    Some(h) => h,
                    None => *focus.insert(focus_window(target)?),
                };
                if !owned_by(h, target) {
                    return Err("off_target_window".into());
                }
                monitor::ensure_window_observable(h)?;
                post(h, background::WM_CHAR, unit as usize, 1)?;
            }
            Msg::Sleep { ms } => wait_checked(ms, || ensure_action_allowed(inhibit))?,
        }
    }
    Ok("pid-events")
}

/// 等待应用处理输入时继续轮询急停，最长只跨过一次文字输入原有的节拍。
fn wait_checked(ms: u64, mut check: impl FnMut() -> Result<(), String>) -> Result<(), String> {
    let started = Instant::now();
    let duration = Duration::from_millis(ms);
    loop {
        check()?;
        let remaining = duration.saturating_sub(started.elapsed());
        if remaining.is_zero() {
            return Ok(());
        }
        std::thread::sleep(remaining.min(Duration::from_millis(keys::TYPE_GAP_MS)));
    }
}

fn input(r: &Record) -> Option<INPUT> {
    Some(match *r {
        Record::Mouse { dx, dy, data, flags } => INPUT {
            r#type: INPUT_MOUSE,
            Anonymous: INPUT_0 {
                mi: MOUSEINPUT {
                    dx,
                    dy,
                    mouseData: data as u32,
                    dwFlags: MOUSE_EVENT_FLAGS(flags),
                    time: 0,
                    dwExtraInfo: EXTRA_INFO,
                },
            },
        },
        Record::Key { vk, scan, flags } => INPUT {
            r#type: INPUT_KEYBOARD,
            Anonymous: INPUT_0 {
                ki: KEYBDINPUT {
                    wVk: VIRTUAL_KEY(vk),
                    wScan: scan,
                    dwFlags: KEYBD_EVENT_FLAGS(flags),
                    time: 0,
                    dwExtraInfo: EXTRA_INFO,
                },
            },
        },
        Record::Sleep { .. } => return None,
    })
}

/// One SendInput call; returns how many records Windows accepted.
fn send(records: &[Record]) -> usize {
    let inputs: Vec<INPUT> = records.iter().filter_map(input).collect();
    if inputs.is_empty() {
        return records.len();
    }
    // SAFETY: a slice of fully initialized INPUT records.
    unsafe { SendInput(&inputs, size_of::<INPUT>() as i32) as usize }
}

/// The virtual screen and the foreground thread's keyboard layout.
fn screen_and_layout() -> (keys::VirtualScreen, HKL) {
    // SAFETY: system metrics and the foreground thread's layout are plain reads.
    unsafe {
        let screen = [
            GetSystemMetrics(SM_XVIRTUALSCREEN),
            GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN),
        ];
        let thread = GetWindowThreadProcessId(GetForegroundWindow(), None);
        (screen, GetKeyboardLayout(thread))
    }
}

fn layout_fn(layout: HKL) -> impl Fn(char) -> Option<i16> {
    move |c| {
        let mut units = [0u16; 2];
        // SAFETY: VkKeyScanExW is a pure lookup in the layout.
        (c.encode_utf16(&mut units).len() == 1).then(|| unsafe { VkKeyScanExW(units[0], layout) })
    }
}

impl WinInput {
    pub(crate) fn with_inhibit(inhibit: Arc<AtomicBool>) -> Self {
        Self {
            inhibit,
            ..Self::default()
        }
    }

    fn uia(&mut self) -> Option<&IUIAutomation> {
        if self.uia.is_none() {
            // 安全性：win::init 已初始化本工作线程的 COM MTA，创建失败时跳过可选读回。
            self.uia = unsafe { CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER) }.ok();
        }
        self.uia.as_ref()
    }

    fn begin_readback(&mut self, target: Option<TargetBinding>) -> Option<Readback> {
        let uia = self.uia()?;
        // 安全性：先确认前台控件的进程和密码属性，之后才能访问其中的文本。
        let el = unsafe { uia.GetFocusedElement() }.ok()?;
        let pid = unsafe { el.CurrentProcessId() }.ok()? as u32;
        if let Some(t) = target
            && (pid != t.pid || probe::start_time(pid) != Some(t.start_time))
        {
            return None;
        }
        let control_type = unsafe { el.CurrentControlType() }.ok()?.0;
        if !keys::reads_back_control(control_type) || is_password_or_under(uia, &el, pid) {
            return None;
        }
        // TextPattern 可同时提供文档与选区。读取失败或超出容量时跳过，避免 ValuePattern 返回截断文本。
        if let Ok(tp) = unsafe { el.GetCurrentPatternAs::<IUIAutomationTextPattern>(UIA_TextPatternId) } {
            let (text, selection) = read_text_pattern(&tp)?;
            return Some(Readback {
                element: el,
                source: TextSource::TextPattern,
                before: keys::FieldSnapshot { text, selection },
            });
        }
        let text = read_value_pattern(&el)?;
        Some(Readback {
            element: el,
            source: TextSource::ValuePattern,
            before: keys::FieldSnapshot { text, selection: None },
        })
    }

    fn drive(&mut self, events: &[PlannedEvent], target: Option<TargetBinding>) -> Result<&'static str, String> {
        let inhibit = Arc::clone(&self.inhibit);
        ensure_action_allowed(&inhibit)?;
        let initial_front = probe::foreground_identity().ok_or("off_target_window: no stable foreground window")?;
        let user_input = monitor::user_input_count;
        let input_at_start = user_input();
        // 安全性：只读取修饰键状态。程序自身持有的键由 Held 排除。
        let modifiers =
            |held: &Held| keys::modifier_guard(&|vk| unsafe { GetAsyncKeyState(vk as i32) } < 0, &keys::held_vks(held));
        let front = || probe::foreground_identity().map_or(0, |identity| identity.hwnd);
        let on_target = |w: isize| target.is_none_or(|t| owned_by(probe::hwnd(w), t));
        let mut watch = keys::TypingWatch::new(&user_input, &modifiers, &front, &on_target);
        watch.check_user(&self.held)?;

        // 首次派发之前预检整条命令，随后逐批重检，防止等待期间窗口覆盖或目标切换。
        let validate_batch = |batch: &[PlannedEvent]| {
            let point_allowed = |x, y| {
                probe::point_identity(x, y).is_some_and(|identity| {
                    monitor::ensure_window_observable(probe::hwnd(identity.hwnd)).is_ok()
                        && target.is_none_or(|t| identity.pid == t.pid && identity.start_time == t.start_time)
                })
            };
            let mut cursor = POINT::default();
            // 安全性：读取当前指针坐标到有效缓冲区。
            unsafe { GetCursorPos(&mut cursor) }.map_err(err("read cursor position"))?;
            keys::require_on_target(
                batch,
                (f64::from(cursor.x), f64::from(cursor.y)),
                &point_allowed,
                Some(initial_front) == probe::foreground_identity(),
            )
        };
        validate_batch(events)?;
        let expected = keys::readback_target(events, &self.held);
        let readback_target = target.unwrap_or(TargetBinding {
            pid: initial_front.pid,
            start_time: initial_front.start_time,
        });
        let readback = expected
            .as_deref()
            .and_then(|_| self.begin_readback(Some(readback_target)));
        let (screen, front_layout) = screen_and_layout();
        let layout = self.held_layout.for_batch(front_layout);
        let driven = keys::drive_guarded(
            events,
            screen,
            &layout_fn(layout),
            &mut self.held,
            &mut send,
            &mut |boundary, held| {
                let mut check = |check_front| {
                    ensure_action_allowed(&inhibit)?;
                    if check_front {
                        watch.check(held)
                    } else {
                        watch.check_user(held)
                    }
                };
                match boundary {
                    DriveBoundary::Batch(batch) => {
                        let keyboard = batch
                            .iter()
                            .any(|event| matches!(event, PlannedEvent::Unicode { .. } | PlannedEvent::KeyDown { .. }));
                        validate_batch(batch)?;
                        check(keyboard)
                    }
                    DriveBoundary::Wait(ms, typing) => wait_checked(ms, || check(typing)),
                }
            },
        );
        self.held_layout.after_batch(&self.held, layout);
        driven?;
        // 在可读取的非密码文本控件中，验证实际插入结果；不把 SendInput 的记录数当作文本写入证明。
        if let (Some(expected), Some(rb), Some(uia)) = (expected.as_deref(), readback, self.uia.as_ref()) {
            let verified = keys::verify_typed(
                &rb.before,
                expected,
                &mut || {
                    let count = user_input();
                    if count == u64::MAX
                        || count != input_at_start
                        || Some(initial_front) != probe::foreground_identity()
                        || ensure_action_allowed(&inhibit).is_err()
                    {
                        return None;
                    }
                    rb.read_after(uia, Some(readback_target))
                },
                &mut |ms| std::thread::sleep(Duration::from_millis(ms)),
            )?;
            if verified {
                return Ok("hid-events-uia-verified");
            }
        }
        Ok("hid-events")
    }
}

impl Input for WinInput {
    fn name(&self) -> &'static str {
        "win32"
    }

    fn post(
        &mut self,
        events: &[PlannedEvent],
        mode: Mode,
        target: Option<TargetBinding>,
    ) -> Result<&'static str, String> {
        match mode {
            Mode::Background => background(events, target.ok_or("no_target_app")?, &self.inhibit),
            Mode::Drive => self.drive(events, target),
            Mode::DryRun | Mode::Guide => Err("bad_command: nothing is posted in this mode".into()),
        }
    }

    fn open_app(&mut self, name: &str, target: Option<TargetBinding>) -> Result<&'static str, String> {
        if target.is_some() {
            return Err("bad_command: opening apps is unavailable during a private window session".into());
        }
        ensure_action_allowed(&self.inhibit)?;
        let before = probe::foreground_identity();
        let input_before = monitor::user_input_count();
        apps::launch(name, || {
            ensure_action_allowed(&self.inhibit)?;
            if before.is_none() || before != probe::foreground_identity() || input_before != monitor::user_input_count()
            {
                return Err("interrupted: the desktop changed during application lookup".into());
            }
            Ok(())
        })
    }

    fn held(&self) -> Vec<String> {
        self.held.names()
    }

    fn release_all(&mut self) -> Result<Vec<String>, String> {
        self.release_with(keys::release_records)
    }

    fn let_go(&mut self) -> Result<Vec<String>, String> {
        self.release_with(keys::let_go_records)
    }
}

type Records = fn(&Held, keys::VirtualScreen, &dyn Fn(char) -> Option<i16>) -> Vec<keys::Record>;

impl WinInput {
    fn release_with(&mut self, records_for: Records) -> Result<Vec<String>, String> {
        if self.held.is_empty() {
            return Ok(Vec::new());
        }
        let names = self.held.names();
        let (screen, front_layout) = screen_and_layout();
        let layout = self.held_layout.for_release(front_layout);
        let records = records_for(&self.held, screen, &layout_fn(layout));
        // Forget them either way: retrying a blocked release would only repeat.
        self.held.clear();
        if send(&records) < records.len() {
            return Err(format!("input: Windows blocked releasing {}", names.join(", ")));
        }
        Ok(names)
    }
}
