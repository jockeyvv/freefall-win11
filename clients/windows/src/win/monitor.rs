//! The user-input monitor: WH_KEYBOARD_LL and WH_MOUSE_LL on a thread of its
//! own with a message loop. Every event is passed on (CallNextHookEx); a copy
//! goes to the session through a channel, via [`crate::hooks`]. Esc twice
//! stops everything; other user input while the agent works takes over.

use std::cell::Cell;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

use freefall_client_core::safety::UserEvent;
use windows::Win32::Foundation::{CloseHandle, HANDLE, HINSTANCE, HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::Security::{
    GetSidSubAuthority, GetSidSubAuthorityCount, GetTokenInformation, TOKEN_MANDATORY_LABEL, TOKEN_QUERY,
    TokenIntegrityLevel,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::RemoteDesktop::{
    WTS_CURRENT_SESSION, WTS_SESSIONSTATE_UNLOCK, WTSActive, WTSFreeMemory, WTSINFOEXW, WTSQuerySessionInformationW,
    WTSSessionInfoEx,
};
use windows::Win32::System::StationsAndDesktops::{GetThreadDesktop, GetUserObjectInformationW, UOI_IO};
use windows::Win32::System::Threading::{
    GetCurrentProcess, GetCurrentProcessId, GetCurrentThreadId, OpenProcess, OpenProcessToken,
    PROCESS_QUERY_LIMITED_INFORMATION,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CallNextHookEx, DispatchMessageW, GetForegroundWindow, GetMessageW, HC_ACTION, KBDLLHOOKSTRUCT, MSG,
    MSLLHOOKSTRUCT, PostThreadMessageW, SetWindowsHookExW, TranslateMessage, UnhookWindowsHookEx, WH_KEYBOARD_LL,
    WH_MOUSE_LL, WM_QUIT,
};
use windows::core::{BOOL, PWSTR};

use crate::hooks::{self, Pumped};

static SINK: OnceLock<Mutex<Option<Sender<UserEvent>>>> = OnceLock::new();
/// Set when GetMessageW fails on the hook thread (the hooks are gone).
static LOST: AtomicBool = AtomicBool::new(false);
static CLOCK: OnceLock<Instant> = OnceLock::new();

fn now() -> f64 {
    CLOCK.get_or_init(Instant::now).elapsed().as_secs_f64()
}

/// 读取进程令牌的完整性级别。缓冲区必须保持有效，内部 SID 指针只在读取期使用。
fn token_integrity(process: HANDLE) -> Result<u32, String> {
    // 安全性：句柄由 OpenProcessToken 创建并关闭一次，缓冲区按令牌结构对齐。
    unsafe {
        let mut token = HANDLE::default();
        OpenProcessToken(process, TOKEN_QUERY, &mut token).map_err(|e| format!("OpenProcessToken: {e}"))?;
        let mut len = 0u32;
        let _ = GetTokenInformation(token, TokenIntegrityLevel, None, 0, &mut len);
        let mut buffer = vec![0u64; (len as usize).div_ceil(size_of::<u64>())];
        let read = GetTokenInformation(
            token,
            TokenIntegrityLevel,
            Some(buffer.as_mut_ptr().cast()),
            len,
            &mut len,
        );
        let _ = CloseHandle(token);
        read.map_err(|e| format!("GetTokenInformation: {e}"))?;
        if (len as usize) < size_of::<TOKEN_MANDATORY_LABEL>() {
            return Err("invalid integrity token".into());
        }
        let sid = (*buffer.as_ptr().cast::<TOKEN_MANDATORY_LABEL>()).Label.Sid;
        if sid.0.is_null() {
            return Err("missing integrity SID".into());
        }
        let count = *GetSidSubAuthorityCount(sid);
        let index = u32::from(count).checked_sub(1).ok_or("invalid integrity SID")?;
        Ok(*GetSidSubAuthority(sid, index))
    }
}

/// 锁屏时 LockApp 仍可能是同完整性级别的前台窗口，因此还需查询会话的锁定标记。
pub(crate) fn session_unlocked() -> bool {
    // 安全性：WTS 以自有分配器返回结构，先校验大小和版本，只读取连接状态和锁定标志。
    unsafe {
        let mut buffer = PWSTR::null();
        let mut bytes = 0;
        if WTSQuerySessionInformationW(None, WTS_CURRENT_SESSION, WTSSessionInfoEx, &mut buffer, &mut bytes).is_err()
            || buffer.is_null()
        {
            return false;
        }
        let unlocked = if (bytes as usize) >= size_of::<WTSINFOEXW>() {
            let info = &*buffer.0.cast::<WTSINFOEXW>();
            info.Level == 1
                && info.Data.WTSInfoExLevel1.SessionState == WTSActive
                && info.Data.WTSInfoExLevel1.SessionFlags as u32 == WTS_SESSIONSTATE_UNLOCK
        } else {
            false
        };
        WTSFreeMemory(buffer.0.cast());
        unlocked
    }
}

/// 保护一次真实系统派发。线程所属桌面失去输入（UAC、锁屏）、钩子已丢失及前台提权均拒绝动作。
pub fn ensure_observable() -> Result<(), String> {
    if LOST.load(Ordering::SeqCst) {
        return Err("interrupted: the input hooks are lost".into());
    }
    if !session_unlocked() {
        return Err("interrupted: the Windows session is locked, disconnected, or unobservable".into());
    }
    // 安全性：GetThreadDesktop 返回借用句柄，用有效 BOOL 缓冲读取 UOI_IO。
    if !input_desktop_active() {
        return Err("interrupted: Windows has switched to another input desktop".into());
    }
    // 安全性：只读取当前前台窗口。
    ensure_window_observable(unsafe { GetForegroundWindow() })
}

pub(crate) fn input_desktop_active() -> bool {
    unsafe {
        let desktop = GetThreadDesktop(GetCurrentThreadId());
        let mut receives_input = BOOL(0);
        desktop.is_ok_and(|desktop| {
            GetUserObjectInformationW(
                HANDLE(desktop.0),
                UOI_IO,
                Some((&mut receives_input as *mut BOOL).cast()),
                size_of::<BOOL>() as u32,
                None,
            )
            .is_ok()
                && receives_input.as_bool()
        })
    }
}

/// 也校验光标位置下的窗口。高权限窗口可能位于鼠标下，而当前前台仍是普通窗口。
pub fn ensure_window_observable(window: HWND) -> Result<(), String> {
    const PREFIX: &str = "interrupted: the window cannot be observed by the input hooks";
    let pid = super::probe::pid_of(window);
    if pid == 0 {
        return Err(format!("{PREFIX}（前台窗口暂时不存在，正在切换应用）"));
    }
    // 安全性：按 PID 读取令牌并关闭临时句柄，不调整任何权限。
    let (ours, theirs) = unsafe {
        let ours = token_integrity(GetCurrentProcess())
            .map_err(|error| format!("{PREFIX}（无法读取 Freefall 进程完整性：{error}）"))?;
        let theirs = if pid == GetCurrentProcessId() {
            Ok(ours)
        } else {
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
                .map_err(|e| format!("OpenProcess: {e}"))
                .and_then(|process| {
                    let integrity = token_integrity(process);
                    let _ = CloseHandle(process);
                    integrity
                })
        };
        (ours, theirs)
    };
    if super::probe::pid_of(window) != pid {
        return Err(format!("{PREFIX}（窗口所属进程已变化）"));
    }
    if hooks::observes_foreground(Some(ours), theirs.as_ref().ok().copied()) {
        return Ok(());
    }
    let app = super::probe::image_path(pid)
        .and_then(|path| {
            std::path::Path::new(&path)
                .file_name()
                .map(|name| name.to_string_lossy().into_owned())
        })
        .unwrap_or_else(|| super::probe::class_name(window));
    let theirs = theirs.map_err(|error| format!("{PREFIX}（{app}, PID {pid}：无法核验目标权限：{error}）"))?;
    Err(format!(
        "{PREFIX}（{app}, PID {pid}：目标完整性级别 {theirs:#x} 高于 Freefall {ours:#x}。请以相同普通用户权限打开目标应用）"
    ))
}

/// Key or button presses and scrolls by the user (not the agent's own
/// tagged input), counted on the hook thread. Drive mode reads it between
/// typed characters to stop a long line at once (`keys::TypingWatch`); the
/// events still go to the session, which decides Esc twice or a takeover.
static USER_INPUT: AtomicU64 = AtomicU64::new(0);

/// The user-input count; `u64::MAX` once the hooks are lost (Esc twice can
/// no longer be seen, so typing stops).
pub fn user_input_count() -> u64 {
    if LOST.load(Ordering::SeqCst) {
        return u64::MAX;
    }
    USER_INPUT.load(Ordering::SeqCst)
}

fn forward(e: Option<UserEvent>) {
    if let Some(e) = &e
        && hooks::counts_as_user_input(e)
    {
        USER_INPUT.fetch_add(1, Ordering::SeqCst);
    }
    if let (Some(e), Some(sink)) = (e, SINK.get())
        && let Ok(guard) = sink.lock()
        && let Some(tx) = guard.as_ref()
    {
        let _ = tx.send(e);
    }
}

unsafe extern "system" fn keyboard(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    if code == HC_ACTION as i32 {
        // SAFETY: for HC_ACTION, lparam points to a KBDLLHOOKSTRUCT.
        let k = unsafe { &*(lparam.0 as *const KBDLLHOOKSTRUCT) };
        forward(hooks::keyboard(wparam.0 as u32, k.vkCode, k.dwExtraInfo, now()));
    }
    // SAFETY: always pass the event on; the monitor never swallows input.
    unsafe { CallNextHookEx(None, code, wparam, lparam) }
}

unsafe extern "system" fn mouse(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    if code == HC_ACTION as i32 {
        // SAFETY: for HC_ACTION, lparam points to an MSLLHOOKSTRUCT.
        let m = unsafe { &*(lparam.0 as *const MSLLHOOKSTRUCT) };
        forward(hooks::mouse(wparam.0 as u32, m.dwExtraInfo, now()));
    }
    // SAFETY: as above.
    unsafe { CallNextHookEx(None, code, wparam, lparam) }
}

pub struct Monitor {
    rx: Receiver<UserEvent>,
    thread: u32,
    loss_reported: Cell<bool>,
}

impl Monitor {
    /// Install both hooks. One monitor per process.
    pub fn start() -> Result<Monitor, String> {
        let (tx, rx) = channel();
        let sink = SINK.get_or_init(|| Mutex::new(None));
        *sink.lock().map_err(|_| "monitor: poisoned")? = Some(tx);
        now();
        LOST.store(false, Ordering::SeqCst);
        let (ready_tx, ready_rx) = channel::<Result<u32, String>>();
        std::thread::Builder::new()
            .name("freefall-input-monitor".into())
            .spawn(move || {
                // SAFETY: hooks are installed and removed on this thread, which
                // runs the message loop they need.
                unsafe {
                    let module = GetModuleHandleW(None).ok().map(|m| HINSTANCE(m.0));
                    let kb = SetWindowsHookExW(WH_KEYBOARD_LL, Some(keyboard), module, 0);
                    let ms = SetWindowsHookExW(WH_MOUSE_LL, Some(mouse), module, 0);
                    let (kb, ms) = match (kb, ms) {
                        (Ok(kb), Ok(ms)) => (kb, ms),
                        (kb, ms) => {
                            if let Ok(h) = kb {
                                let _ = UnhookWindowsHookEx(h);
                            }
                            if let Ok(h) = ms {
                                let _ = UnhookWindowsHookEx(h);
                            }
                            let _ = ready_tx.send(Err("monitor: cannot install the low-level hooks".into()));
                            return;
                        }
                    };
                    let _ = ready_tx.send(Ok(GetCurrentThreadId()));
                    let mut msg = MSG::default();
                    loop {
                        match hooks::pumped(GetMessageW(&mut msg, None, 0, 0).0) {
                            Pumped::Message => {
                                let _ = TranslateMessage(&msg);
                                DispatchMessageW(&msg);
                            }
                            Pumped::Quit => break,
                            Pumped::Failed => {
                                // Never spin on -1: end the loop and stop the session.
                                LOST.store(true, Ordering::SeqCst);
                                break;
                            }
                        }
                    }
                    let _ = UnhookWindowsHookEx(kb);
                    let _ = UnhookWindowsHookEx(ms);
                }
            })
            .map_err(|e| format!("monitor: {e}"))?;
        let thread = ready_rx
            .recv_timeout(Duration::from_secs(5))
            .map_err(|_| "monitor: hook thread did not start")??;
        Ok(Monitor {
            rx,
            thread,
            loss_reported: Cell::new(false),
        })
    }

    /// Everything the user did since the last call. If the hook thread died,
    /// Esc twice can no longer be seen: report it as pressed (fail-safe).
    pub fn drain(&self) -> Vec<UserEvent> {
        let mut events: Vec<UserEvent> = self.rx.try_iter().collect();
        if LOST.load(Ordering::SeqCst) && !self.loss_reported.replace(true) {
            events.extend(hooks::hooks_lost(now()));
        }
        events
    }
}

impl Drop for Monitor {
    fn drop(&mut self) {
        if let Some(sink) = SINK.get()
            && let Ok(mut g) = sink.lock()
        {
            *g = None;
        }
        // SAFETY: ends the hook thread's message loop; it unhooks itself.
        unsafe {
            let _ = PostThreadMessageW(self.thread, WM_QUIT, WPARAM(0), LPARAM(0));
        }
    }
}
