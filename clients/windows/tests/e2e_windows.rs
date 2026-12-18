//! End to end on a real Windows desktop (the windows-latest runner): the real
//! backends against the Win32 fixture app and the real brain with a scripted
//! fake model. Private mode, background mode: the client reads the fixture's
//! UI Automation tree, the scripted planner types into the Name field and
//! presses the button by element number, and the fixture reports the press.
//! Also: a full-screen frame, and the hooks seeing Esc twice.
//!
//! These inject input and capture the screen, so they only run when
//! FREEFALL_WINDOWS_E2E=1 (CI sets it); elsewhere they return at once. With
//! it set, the Private-mode test needs FREEFALL_PYTHON pointing at a Python
//! with the brain installed, and fails without it rather than skipping.
#![cfg(windows)]

use std::cell::RefCell;
use std::io::{BufRead, BufReader};
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::rc::Rc;
use std::sync::mpsc::{Receiver, channel};
use std::time::{Duration, Instant};

use freefall_client_core::backend::{Accessibility, AxAction, Capture, Frame};
use freefall_client_core::privacy::{self, AxNode, CapturePlan, CaptureScope, TargetBinding, WindowInfo};
use freefall_client_core::protocol::{AxElement, BrainEvent, DisplayInfo, Mode};
use freefall_client_core::safety::{Decision, InputArbiter};
use freefall_client_core::transport::WsTransport;
use freefall_client_core::{Client, ClientConfig};
use freefall_windows::{CLIENT_NAME, win};

const SECRET: &str = "fixture-secret-7f3a";

fn enabled() -> bool {
    if std::env::var("FREEFALL_WINDOWS_E2E").as_deref() != Ok("1") {
        eprintln!("skipped: set FREEFALL_WINDOWS_E2E=1 on a Windows desktop you can give to the test");
        return false;
    }
    true
}

#[test]
fn locked_console_rejects_desktop_actions() {
    // 在明确锁屏的 Windows 11 控制台会话运行，验证前台仍有窗口时也拒绝执行。
    if std::env::var("FREEFALL_WINDOWS_LOCKED_E2E").as_deref() != Ok("1") {
        return;
    }
    let error = win::monitor::ensure_observable().unwrap_err();
    assert!(error.contains("locked"), "实际拒绝原因：{error}");
}

/// A remote session can still be connected while a different desktop owns
/// input. Run explicitly in that state without injecting any input.
#[test]
fn noninteractive_desktop_rejects_desktop_actions() {
    if std::env::var("FREEFALL_WINDOWS_NONINTERACTIVE_E2E").as_deref() != Ok("1") {
        return;
    }
    let error = win::monitor::ensure_observable().unwrap_err();
    assert!(
        error.contains("switched to another input desktop"),
        "actual refusal: {error}"
    );
}

/// 测试进程由非前台构建工具创建，Windows 可拒绝 SetForegroundWindow。
/// 通过一次真实点击激活自有测试窗口，先确认实际命中，避免点击用户的窗口。
fn activate_test_window(window: windows::Win32::Foundation::HWND) {
    use windows::Win32::Foundation::{POINT, RECT};
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        INPUT, INPUT_0, INPUT_MOUSE, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, MOUSEINPUT, SendInput,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        GA_ROOT, GetAncestor, GetCursorPos, GetForegroundWindow, GetWindowRect, HWND_TOPMOST, SWP_NOACTIVATE,
        SWP_NOMOVE, SWP_NOSIZE, SWP_SHOWWINDOW, SetCursorPos, SetWindowPos, WindowFromPoint,
    };

    // 安全性：仅提升已创建的测试窗口，点击前复核指针物理命中，最终恢复原指针位置。
    unsafe {
        if GetForegroundWindow() == window {
            return;
        }
        SetWindowPos(
            window,
            Some(HWND_TOPMOST),
            0,
            0,
            0,
            0,
            SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW,
        )
        .unwrap();
        let mut rect = RECT::default();
        GetWindowRect(window, &mut rect).unwrap();
        let point = POINT {
            x: (rect.left + rect.right) / 2,
            y: rect.bottom - 18,
        };
        let mut original = POINT::default();
        GetCursorPos(&mut original).unwrap();
        let deadline = Instant::now() + Duration::from_secs(2);
        while GetAncestor(WindowFromPoint(point), GA_ROOT) != window && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(10));
        }
        let hit = GetAncestor(WindowFromPoint(point), GA_ROOT);
        assert_eq!(
            hit,
            window,
            "测试窗口被其他窗口遮挡，命中窗口类为 {}",
            win::probe::class_name(hit)
        );
        SetCursorPos(point.x, point.y).unwrap();
        let events = [MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP].map(|flags| INPUT {
            r#type: INPUT_MOUSE,
            Anonymous: INPUT_0 {
                mi: MOUSEINPUT {
                    dwFlags: flags,
                    ..Default::default()
                },
            },
        });
        let sent = SendInput(&events, size_of::<INPUT>() as i32);
        let deadline = Instant::now() + Duration::from_secs(2);
        while GetForegroundWindow() != window && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(10));
        }
        SetCursorPos(original.x, original.y).unwrap();
        assert_eq!(sent, 2, "Windows 未接受用于激活测试窗口的点击");
        assert_eq!(GetForegroundWindow(), window, "系统仍未激活测试窗口");
    }
}

fn repo() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("..").join("..")
}

struct Proc(Child);

impl Drop for Proc {
    fn drop(&mut self) {
        drop(self.0.stdin.take());
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

fn lines(child: &mut Child) -> Receiver<String> {
    let (tx, rx) = channel();
    let out = child.stdout.take().unwrap();
    std::thread::spawn(move || {
        for line in BufReader::new(out).lines().map_while(Result::ok) {
            if tx.send(line).is_err() {
                break;
            }
        }
    });
    rx
}

/// The real brain with the scripted fake model, reading its replies from `script`.
/// Only called once `enabled()`: with FREEFALL_WINDOWS_E2E=1 a missing
/// FREEFALL_PYTHON fails the test, so a CI step without it cannot pass by
/// skipping.
fn brain(script: &PathBuf) -> (Proc, String) {
    let python = std::env::var("FREEFALL_PYTHON")
        .expect("FREEFALL_WINDOWS_E2E=1 needs FREEFALL_PYTHON: a Python with the brain installed");
    let root = repo();
    let data = root.join(".scratch").join("fake-brain-windows");
    std::fs::create_dir_all(&data).unwrap();
    let mut child = Command::new(python)
        .arg(root.join("clients").join("scripts").join("fake_brain.py"))
        .args(["--provider", "fake:scripted", "--data-dir"])
        .arg(&data)
        .current_dir(&root)
        .env("FREEFALL_FAKE_SCRIPT_FILE", script)
        .env_remove("OPENAI_API_KEY")
        .env_remove("ANTHROPIC_API_KEY")
        .env_remove("GEMINI_API_KEY")
        .env_remove("OPENROUTER_API_KEY")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::inherit())
        .spawn()
        .expect("start the fake brain");
    let rx = lines(&mut child);
    let line = rx
        .recv_timeout(Duration::from_secs(30))
        .expect("fake brain printed no port");
    let port = line
        .trim()
        .strip_prefix("PORT ")
        .unwrap_or_else(|| panic!("fake brain said {line:?}"))
        .to_string();
    (Proc(child), format!("ws://127.0.0.1:{port}/v1/session"))
}

struct Fixture {
    _proc: Proc,
    pid: u32,
    out: Receiver<String>,
}

fn fixture() -> Fixture {
    let mut child = Command::new(env!("CARGO_BIN_EXE_freefall-fixture"))
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .expect("start the fixture");
    let out = lines(&mut child);
    let ready = out.recv_timeout(Duration::from_secs(10)).expect("fixture not ready");
    let pid = ready
        .strip_prefix("ready pid=")
        .and_then(|p| p.parse().ok())
        .unwrap_or_else(|| panic!("{ready:?}"));
    Fixture {
        _proc: Proc(child),
        pid,
        out,
    }
}

fn activate_fixture(fixture: &Fixture) {
    let window = win::probe::raw_windows()
        .into_iter()
        .find(|window| window.pid == fixture.pid && window.on_screen())
        .expect("the test fixture window is visible");
    activate_test_window(win::probe::hwnd(window.hwnd));
}

/// Records every tree the real backend returns.
struct RecordingAx {
    inner: Box<dyn Accessibility>,
    trees: Rc<RefCell<Vec<Vec<AxNode>>>>,
    reads: Rc<RefCell<Vec<TargetBinding>>>,
}

impl Accessibility for RecordingAx {
    fn tree(&mut self, target: TargetBinding, region: [f64; 4], frame: [u32; 2]) -> Result<Vec<AxNode>, String> {
        self.reads.borrow_mut().push(target);
        let t = self.inner.tree(target, region, frame)?;
        self.trees.borrow_mut().push(t.clone());
        Ok(t)
    }
    fn act(&mut self, target: TargetBinding, element: &AxElement, action: &AxAction) -> Result<&'static str, String> {
        self.inner.act(target, element, action)
    }
}

/// Owner, width and height of one captured frame.
type FrameRecord = (Option<TargetBinding>, u32, u32);

/// Records the owner and size of every frame.
struct RecordingCapture {
    inner: Box<dyn Capture>,
    frames: Rc<RefCell<Vec<FrameRecord>>>,
}

impl Capture for RecordingCapture {
    fn displays(&self) -> Vec<DisplayInfo> {
        self.inner.displays()
    }
    fn display_bounds(&self, display: u32) -> Option<[f64; 4]> {
        self.inner.display_bounds(display)
    }
    fn windows(&self) -> Vec<WindowInfo> {
        self.inner.windows()
    }
    fn grab(&mut self, display: u32, plan: &CapturePlan) -> Result<Frame, String> {
        let f = self.inner.grab(display, plan)?;
        assert_eq!(&f.jpeg[..2], &[0xFF, 0xD8], "a JPEG");
        self.frames.borrow_mut().push((f.owner, f.width, f.height));
        Ok(f)
    }
}

fn values(nodes: &[AxNode], out: &mut Vec<String>) {
    for n in nodes {
        out.extend(n.value.clone());
        out.extend(n.title.clone());
        out.extend(n.label.clone());
        values(&n.children, out);
    }
}

#[test]
fn private_background_session_types_and_presses_through_ui_automation() {
    if !enabled() {
        return;
    }
    let script = repo().join(".scratch").join("windows-e2e-script.txt");
    std::fs::create_dir_all(script.parent().unwrap()).unwrap();
    std::fs::write(&script, "done \"nothing yet\"\n").unwrap();
    let (_brain, url) = brain(&script);
    win::init().unwrap();
    let fx = fixture();

    let deadline = Instant::now() + Duration::from_secs(10);
    let target = loop {
        match win::find_target("freefall-fixture") {
            Ok(t) => break t,
            Err(e) if Instant::now() > deadline => panic!("{e}"),
            Err(_) => std::thread::sleep(Duration::from_millis(100)),
        }
    };
    assert_eq!(target.pid, fx.pid);

    // A Background session: focus-stealing UIA actions are refused (#747);
    // typing (SetValue) and pressing (Invoke) still run.
    let mut b = win::backends(Some(target), true).unwrap();
    let trees = Rc::new(RefCell::new(Vec::new()));
    let reads = Rc::new(RefCell::new(Vec::new()));
    let frames = Rc::new(RefCell::new(Vec::new()));
    b.ax = Box::new(RecordingAx {
        inner: b.ax,
        trees: trees.clone(),
        reads: reads.clone(),
    });
    b.capture = Box::new(RecordingCapture {
        inner: b.capture,
        frames: frames.clone(),
    });

    let mut cfg = ClientConfig::new(CLIENT_NAME);
    cfg.mode = Mode::Background;
    cfg.scope = CaptureScope::Private {
        display: 1,
        binding: target,
        name: "freefall-fixture".into(),
    };
    assert_eq!(cfg.platform.as_deref(), Some("windows"));
    let t = WsTransport::connect(&url, Duration::from_secs(5)).unwrap();
    let mut c = Client::new(cfg, t, b);
    c.start(Duration::from_secs(10)).unwrap();
    assert!(c.capture_once().unwrap(), "first Private-mode frame: {:?}", c.log);

    // Number the elements exactly as the client did, then script the planner.
    let (owner, w, h) = *frames.borrow().last().unwrap();
    assert_eq!(owner, Some(target), "Private-mode frames come from the target only");
    let tree = trees.borrow().last().unwrap().clone();
    let (table, _) = privacy::element_table(&tree, target, [w, h]);
    let field = table
        .iter()
        .find(|e| e.role == "field")
        .unwrap_or_else(|| panic!("no field in {table:?}"));
    let button = table
        .iter()
        .find(|e| e.title.as_deref() == Some("Press me"))
        .unwrap_or_else(|| panic!("no button in {table:?}"));
    assert_eq!(
        table.iter().filter(|e| e.role == "field").count(),
        1,
        "the password field is never listed: {table:?}"
    );
    std::fs::write(
        &script,
        format!(
            "type #{} \"hello from freefall\"\npress #{}\ndone \"typed and pressed\"\n",
            field.n.unwrap(),
            button.n.unwrap()
        ),
    )
    .unwrap();

    c.send_text("fill in the name and press the button").unwrap();
    let deadline = Instant::now() + Duration::from_secs(40);
    let mut last = Instant::now();
    loop {
        assert!(
            Instant::now() < deadline,
            "task did not finish: {:?} {:?}",
            c.results,
            c.log
        );
        if let Some(BrainEvent::TaskUpdated(t)) = c.pump(Duration::from_millis(100)).unwrap()
            && t.state == "done"
        {
            break;
        }
        if last.elapsed() > Duration::from_millis(500) {
            c.capture_once().unwrap();
            last = Instant::now();
        }
    }
    let via: Vec<String> = c
        .results
        .iter()
        .map(|r| r.observed.as_ref().map(|o| o["via"].to_string()).unwrap_or_default())
        .collect();
    assert!(c.results.iter().all(|r| r.ok), "{:?}", c.results);
    assert!(via.iter().any(|v| v.contains("ax-value")), "{via:?}");
    assert!(via.iter().any(|v| v.contains("ax-press")), "{via:?}");
    let pressed = fx
        .out
        .recv_timeout(Duration::from_secs(5))
        .expect("the fixture saw no press");
    assert_eq!(pressed, "pressed name=hello from freefall");

    // Privacy: the secret never left the client, nothing else was read.
    let mut seen = Vec::new();
    for t in trees.borrow().iter() {
        values(t, &mut seen);
    }
    assert!(
        !seen.iter().any(|v| v.contains(SECRET)),
        "the password field was read: {seen:?}"
    );
    assert!(reads.borrow().iter().all(|r| *r == target));
    assert!(frames.borrow().iter().all(|(o, _, _)| *o == Some(target)));
}

#[test]
fn full_screen_capture_sends_the_primary_display() {
    if !enabled() {
        return;
    }
    // Each step is logged first, so a crash in native code names its call.
    eprintln!("capture e2e: backends");
    win::init().unwrap();
    let mut b = win::backends(None, false).unwrap();
    let bounds = b.capture.display_bounds(1).unwrap();
    eprintln!("capture e2e: display 1 is {bounds:?}, grabbing");
    let plan = privacy::plan_capture(&CaptureScope::FullScreen { display: 1 }, bounds, &[]).unwrap();
    let f = b.capture.grab(1, &plan).unwrap();
    eprintln!("capture e2e: frame {}x{}", f.width, f.height);
    assert_eq!(&f.jpeg[..2], &[0xFF, 0xD8]);
    assert_eq!(f.owner, None);
    assert!(f.width as f64 <= bounds[2] && f.width <= 1920 && f.height > 0);
}

#[test]
fn the_hooks_see_the_users_escape_twice_and_ignore_the_agents() {
    if !enabled() {
        return;
    }
    win::init().unwrap();
    let fx = fixture();
    activate_fixture(&fx);
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        INPUT, INPUT_0, INPUT_KEYBOARD, KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_KEYUP, SendInput, VK_ESCAPE,
    };
    let monitor = win::monitor::Monitor::start().unwrap();
    let esc = |extra: usize| {
        assert_eq!(win::probe::foreground_identity().map(|window| window.pid), Some(fx.pid));
        let key = |flags| INPUT {
            r#type: INPUT_KEYBOARD,
            Anonymous: INPUT_0 {
                ki: KEYBDINPUT {
                    wVk: VK_ESCAPE,
                    wScan: 0,
                    dwFlags: flags,
                    time: 0,
                    dwExtraInfo: extra,
                },
            },
        };
        let inputs = [key(KEYBD_EVENT_FLAGS(0)), key(KEYEVENTF_KEYUP)];
        // SAFETY: two initialized keyboard records.
        unsafe { SendInput(&inputs, size_of::<INPUT>() as i32) };
        std::thread::sleep(Duration::from_millis(50));
    };
    // The agent's own Esc (tagged) twice: ignored.
    esc(freefall_windows::keys::EXTRA_INFO);
    esc(freefall_windows::keys::EXTRA_INFO);
    std::thread::sleep(Duration::from_millis(200));
    let mut a = InputArbiter::new();
    let decisions: Vec<Decision> = monitor.drain().into_iter().map(|e| a.observe(e, true)).collect();
    assert!(!decisions.is_empty(), "the hooks saw nothing");
    assert!(decisions.iter().all(|d| *d == Decision::Ignore), "{decisions:?}");
    // The same keys untagged (as if the user pressed them): Esc twice stops everything.
    esc(0);
    esc(0);
    std::thread::sleep(Duration::from_millis(200));
    let decisions: Vec<Decision> = monitor.drain().into_iter().map(|e| a.observe(e, true)).collect();
    assert!(decisions.contains(&Decision::KillAll), "{decisions:?}");
}

/// 在实际 Windows 桌面上直接验证驱动后端的持键、释放及目标窗口限制。
#[test]
fn drive_holds_are_tracked_released_and_kept_on_the_target() {
    if !enabled() {
        return;
    }
    use freefall_client_core::plan::PlannedEvent;
    use windows::Win32::UI::Input::KeyboardAndMouse::GetAsyncKeyState;
    win::init().unwrap();
    let fx = fixture();
    let deadline = Instant::now() + Duration::from_secs(10);
    let target = loop {
        match win::find_target("freefall-fixture") {
            Ok(t) => break t,
            Err(e) if Instant::now() > deadline => panic!("{e}"),
            Err(_) => std::thread::sleep(Duration::from_millis(100)),
        }
    };
    assert_eq!(target.pid, fx.pid);
    activate_fixture(&fx);
    let mut b = win::backends(Some(target), false).unwrap();
    // SAFETY: reads key state only.
    let lshift_down = || unsafe { GetAsyncKeyState(0xA0) } < 0;

    // Full screen drive: hold shift, then a second post is not blocked by
    // the agent's own shift (the modifier guard leaves it out).
    let hold = [PlannedEvent::KeyDown { key: "shift".into() }];
    assert_eq!(b.input.post(&hold, Mode::Drive, None).unwrap(), "hid-events");
    assert!(lshift_down());
    assert_eq!(b.input.held(), ["shift"]);
    assert!(
        b.input
            .post(&[PlannedEvent::Sleep { ms: 1 }], Mode::Drive, None)
            .is_ok(),
        "own hold is not the user's"
    );
    // Esc twice, takeover and exit all go through release_all.
    assert_eq!(b.input.release_all().unwrap(), ["shift"]);
    assert!(!lshift_down(), "shift is up again");
    assert!(b.input.held().is_empty());

    // Private mode drive: a point far outside the fixture's window is refused
    // before anything is sent (the fixture sits at 120,120, 440x200).
    let away = [
        PlannedEvent::MouseMove { x: 5.0, y: 5.0 },
        PlannedEvent::MouseDown {
            button: freefall_client_core::lines::Button::Left,
        },
    ];
    assert!(
        b.input
            .post(&away, Mode::Drive, Some(target))
            .unwrap_err()
            .contains("off_target_window")
    );
    assert!(b.input.held().is_empty(), "nothing went down");
}

#[test]
fn drive_typing_readback_verifies_arrived_text_and_skips_passwords() {
    if !enabled() {
        return;
    }
    eprintln!("readback: checking desktop");
    win::monitor::ensure_observable().expect("运行真实键盘输入验收前，需保持本机 Windows 桌面已解锁");
    use freefall_client_core::plan::PlannedEvent;
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::Graphics::Gdi::{COLOR_WINDOW, HBRUSH};
    use windows::Win32::System::LibraryLoader::{GetModuleHandleW, LoadLibraryW};
    use windows::Win32::UI::Input::KeyboardAndMouse::SetFocus;
    use windows::Win32::UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, ES_AUTOHSCROLL, ES_AUTOVSCROLL, ES_MULTILINE,
        ES_PASSWORD, ES_READONLY, GetForegroundWindow, GetMessageW, GetWindowTextW, MSG, PostMessageW, PostQuitMessage,
        RegisterClassW, SW_SHOW, SendMessageW, SetForegroundWindow, ShowWindow, TranslateMessage, WINDOW_EX_STYLE,
        WINDOW_STYLE, WM_APP, WM_CLOSE, WM_DESTROY, WNDCLASSW, WS_BORDER, WS_CHILD, WS_POPUP, WS_VISIBLE,
    };
    use windows::core::{PCWSTR, w};

    const WM_FOCUS_CHILD: u32 = WM_APP + 1;
    const EM_SETSEL: u32 = 0x00B1;
    const EM_LIMITTEXT: u32 = 0x00C5;
    const WM_SETTEXT: u32 = 0x000C;

    extern "system" fn wndproc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        match msg {
            WM_FOCUS_CHILD => {
                // 安全性：目标和子控件均由本测试创建，句柄随测试消息传递。
                unsafe {
                    let _ = SetForegroundWindow(hwnd);
                    let _ = SetFocus(Some(HWND(wparam.0 as *mut _)));
                }
                LRESULT(0)
            }
            WM_CLOSE => {
                // 安全性：关闭的是本测试创建的窗口。
                unsafe {
                    let _ = DestroyWindow(hwnd);
                }
                LRESULT(0)
            }
            WM_DESTROY => {
                // 安全性：结束当前测试 UI 线程的消息循环。
                unsafe { PostQuitMessage(0) };
                LRESULT(0)
            }
            // 安全性：其余消息交给标准窗口过程。
            _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
        }
    }

    fn text_of(h: HWND) -> String {
        let mut buf = [0u16; 256];
        // 安全性：测试子控件与输出缓冲区均有效。
        let n = unsafe { GetWindowTextW(h, &mut buf) };
        String::from_utf16_lossy(&buf[..n.max(0) as usize])
    }

    eprintln!("readback: initialize COM");
    win::init().unwrap();
    // 安全性：只读取原前台窗口，测试退出时尽可能恢复。
    let prev_fg = unsafe { GetForegroundWindow() }.0 as isize;
    let (tx, rx) = channel::<[isize; 6]>();
    let ui = std::thread::spawn(move || {
        // 安全性：临时 Win32 窗口和编辑控件由独立测试 UI 线程维护。
        unsafe {
            let _ = LoadLibraryW(w!("msftedit.dll")).expect("msftedit.dll");
            let inst = GetModuleHandleW(None).unwrap();
            let class = w!("FreefallReadbackE2E");
            let wc = WNDCLASSW {
                lpfnWndProc: Some(wndproc),
                hInstance: inst.into(),
                lpszClassName: class,
                hbrBackground: HBRUSH((COLOR_WINDOW.0 + 1) as isize as *mut _),
                ..Default::default()
            };
            RegisterClassW(&wc);
            let main = CreateWindowExW(
                WINDOW_EX_STYLE(0),
                class,
                w!("Freefall Readback E2E"),
                WS_POPUP | WS_BORDER | WS_VISIBLE,
                140,
                140,
                420,
                220,
                None,
                None,
                Some(inst.into()),
                None,
            )
            .unwrap();
            let child = |cls: PCWSTR, title: PCWSTR, style: u32, y: i32| {
                CreateWindowExW(
                    WINDOW_EX_STYLE(0),
                    cls,
                    title,
                    WS_CHILD | WS_VISIBLE | WS_BORDER | WINDOW_STYLE(style),
                    12,
                    y,
                    380,
                    28,
                    Some(main),
                    None,
                    Some(inst.into()),
                    None,
                )
                .unwrap()
            };
            let edit_rw = child(w!("EDIT"), w!(""), ES_AUTOHSCROLL as u32, 12);
            let edit_ro = child(w!("EDIT"), w!("fixed"), (ES_AUTOHSCROLL | ES_READONLY) as u32, 48);
            let secret: Vec<u16> = SECRET.encode_utf16().chain(Some(0)).collect();
            let edit_pw = child(
                w!("EDIT"),
                PCWSTR(secret.as_ptr()),
                (ES_AUTOHSCROLL | ES_PASSWORD | ES_READONLY) as u32,
                84,
            );
            let rich_rw = child(w!("RICHEDIT50W"), w!(""), (ES_MULTILINE | ES_AUTOVSCROLL) as u32, 120);
            let rich_ro = child(
                w!("RICHEDIT50W"),
                w!("locked"),
                (ES_MULTILINE | ES_READONLY) as u32,
                156,
            );
            let _ = ShowWindow(main, SW_SHOW);
            let _ = SetForegroundWindow(main);
            tx.send([main, edit_rw, edit_ro, edit_pw, rich_rw, rich_ro].map(|h| h.0 as isize))
                .unwrap();
            let mut msg = MSG::default();
            while freefall_windows::hooks::pumped(GetMessageW(&mut msg, None, 0, 0).0)
                == freefall_windows::hooks::Pumped::Message
            {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    });

    eprintln!("readback: waiting for window");
    let handles = rx.recv_timeout(Duration::from_secs(5)).expect("ui window");
    let [main, edit_rw, edit_ro, edit_pw, rich_rw, rich_ro] = handles.map(|h| HWND(h as *mut _));

    struct Cleanup(isize, isize, Option<std::thread::JoinHandle<()>>);
    impl Drop for Cleanup {
        fn drop(&mut self) {
            // 安全性：只关闭测试创建的窗口，再尝试恢复之前的前台窗口。
            unsafe {
                let _ = PostMessageW(Some(HWND(self.0 as *mut _)), WM_CLOSE, WPARAM(0), LPARAM(0));
            }
            if let Some(h) = self.2.take() {
                let _ = h.join();
            }
            if self.1 != 0 {
                // 安全性：恢复原窗口由 Windows 决定是否允许，不会写入其内容。
                unsafe {
                    let _ = SetForegroundWindow(HWND(self.1 as *mut _));
                }
            }
        }
    }
    let _cleanup = Cleanup(handles[0], prev_fg, Some(ui));
    activate_test_window(main);

    let focus = |child: HWND| {
        // 安全性：WM_FOCUS_CHILD 在自有 UI 线程同步改变测试控件焦点。
        unsafe { SendMessageW(main, WM_FOCUS_CHILD, Some(WPARAM(child.0 as usize)), Some(LPARAM(0))) };
        let deadline = Instant::now() + Duration::from_millis(500);
        // 安全性：只查询当前前台窗口句柄。
        while unsafe { GetForegroundWindow() } != main && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(10));
        }
        std::thread::sleep(Duration::from_millis(20));
    };

    let me = std::process::id();
    let target = TargetBinding {
        pid: me,
        start_time: win::probe::start_time(me).unwrap(),
    };
    eprintln!("readback: creating backends");
    let mut b = win::backends(Some(target), false).unwrap();
    let type_text = |text: &str| [PlannedEvent::Unicode { text: text.into() }];

    // 普通 Win32 编辑框通过 ValuePattern 验证混合中文、英文和非 BMP 字符。
    eprintln!("readback: typing");
    focus(edit_rw);
    assert_eq!(
        b.input
            .post(&type_text("你好 Freefall 🌍"), Mode::Drive, Some(target))
            .unwrap(),
        "hid-events-uia-verified"
    );
    assert_eq!(text_of(edit_rw), "你好 Freefall 🌍");

    // 编辑框只接收前 5 个字符。SendInput 接受了全部事件，UIA 读回发现截断。
    let empty_u16 = [0u16];
    // 安全性：测试编辑框仍有效，文本以 UTF-16 的空字符结尾。
    unsafe {
        SendMessageW(
            edit_rw,
            WM_SETTEXT,
            Some(WPARAM(0)),
            Some(LPARAM(empty_u16.as_ptr() as isize)),
        );
        SendMessageW(edit_rw, EM_LIMITTEXT, Some(WPARAM(5)), Some(LPARAM(0)));
    }
    focus(edit_rw);
    let err = b
        .input
        .post(&type_text("123456789"), Mode::Drive, Some(target))
        .unwrap_err();
    assert!(err.contains("did not arrive"), "{err}");
    assert!(!err.contains("123456789"), "error must not leak typed text: {err}");
    assert_eq!(text_of(edit_rw), "12345");

    // 只读编辑框拒绝全部输入，返回的错误不得包含原文本或输入内容。
    focus(edit_ro);
    let err = b
        .input
        .post(&type_text("dropme"), Mode::Drive, Some(target))
        .unwrap_err();
    assert!(err.contains("did not arrive"), "{err}");
    assert!(!err.contains("dropme") && !err.contains("fixed"), "{err}");

    // 密码框不得进入读回阶段，返回值只能表示事件派发。
    focus(edit_pw);
    assert_eq!(
        b.input.post(&type_text("ab"), Mode::Drive, Some(target)).unwrap(),
        "hid-events"
    );

    // RichEdit 通过 TextPattern 验证中文替换所选区域。
    let seed: Vec<u16> = "abcdef".encode_utf16().chain(Some(0)).collect();
    // 安全性：测试 RichEdit 仍有效，文本以 UTF-16 的空字符结尾。
    unsafe {
        SendMessageW(
            rich_rw,
            WM_SETTEXT,
            Some(WPARAM(0)),
            Some(LPARAM(seed.as_ptr() as isize)),
        );
        SendMessageW(rich_rw, EM_SETSEL, Some(WPARAM(2)), Some(LPARAM(4)));
    }
    focus(rich_rw);
    assert_eq!(
        b.input.post(&type_text("中文"), Mode::Drive, Some(target)).unwrap(),
        "hid-events-uia-verified"
    );
    assert_eq!(text_of(rich_rw), "ab中文ef");

    // RichEdit 只读控件也会拒绝写入，读回结果必须识别该失败。
    focus(rich_ro);
    let err = b.input.post(&type_text("nope"), Mode::Drive, Some(target)).unwrap_err();
    assert!(err.contains("did not arrive"), "{err}");
    assert!(!err.contains("nope") && !err.contains("locked"), "{err}");
}

/// Optional browser-specific regression on a fresh Chrome profile and a local page.
#[test]
fn chrome_address_bar_navigates_to_local_page() {
    let Some(chrome) = std::env::var_os("FREEFALL_CHROME_E2E") else {
        return;
    };
    use freefall_client_core::plan::PlannedEvent;
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
    use windows::Win32::UI::Accessibility::{
        CUIAutomation, IUIAutomation, IUIAutomationValuePattern, UIA_ValuePatternId,
    };

    win::init().unwrap();
    win::monitor::ensure_observable().unwrap();
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_millis();
    let profile = repo()
        .join(".scratch")
        .join(format!("chrome-e2e-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&profile).unwrap();
    let server = TcpListener::bind(("127.0.0.1", 0)).unwrap();
    let url = format!("http://{}/freefall-check", server.local_addr().unwrap());
    server.set_nonblocking(true).unwrap();
    let page = std::thread::spawn(move || {
        let deadline = Instant::now() + Duration::from_secs(30);
        while Instant::now() < deadline {
            if let Ok((mut stream, _)) = server.accept() {
                stream.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
                let mut request = [0; 4096];
                let n = stream.read(&mut request).unwrap_or(0);
                let body = "<title>Freefall Browser Check</title><p>Local browser fixture</p>";
                let response = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                );
                if request[..n].starts_with(b"GET /freefall-check ") {
                    stream.write_all(response.as_bytes()).unwrap();
                    return true;
                }
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        false
    });
    let browser = Proc(
        Command::new(chrome)
            .arg(format!("--user-data-dir={}", profile.display()))
            .args([
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-background-networking",
                "--disable-component-update",
                "--disable-sync",
                "--disable-extensions",
                "--new-window",
                "about:blank",
            ])
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
            .unwrap(),
    );
    let pid = browser.0.id();
    let deadline = Instant::now() + Duration::from_secs(15);
    let window = loop {
        if let Some(window) = win::probe::raw_windows()
            .into_iter()
            .find(|w| w.pid == pid && w.on_screen() && w.class == "Chrome_WidgetWin_1")
        {
            break window.hwnd;
        }
        assert!(Instant::now() < deadline, "test Chrome window did not appear");
        std::thread::sleep(Duration::from_millis(50));
    };
    activate_test_window(win::probe::hwnd(window));
    let target = TargetBinding {
        pid,
        start_time: win::probe::start_time(pid).unwrap(),
    };
    let _monitor = win::monitor::Monitor::start().unwrap();
    let mut backend = win::backends(Some(target), false).unwrap();
    let down = |key: &str| PlannedEvent::KeyDown { key: key.into() };
    let up = |key: &str| PlannedEvent::KeyUp { key: key.into() };
    backend
        .input
        .post(
            &[down("ctrl"), down("l"), up("l"), up("ctrl")],
            Mode::Drive,
            Some(target),
        )
        .unwrap();
    std::thread::sleep(Duration::from_millis(300));
    let result = backend.input.post(
        &[PlannedEvent::Unicode { text: url.clone() }],
        Mode::Drive,
        Some(target),
    );
    eprintln!("Chrome address typing: {result:?}");
    if let Err(error) = result {
        assert_eq!(error, "input: typed text did not arrive in the focused field");
    }
    // Independently re-read the address after typing, before submitting it.
    // Never send Return unless the address is the isolated local test URL.
    let uia: IUIAutomation = unsafe { CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER) }.unwrap();
    let field = unsafe { uia.GetFocusedElement() }.unwrap();
    assert_eq!(unsafe { field.CurrentProcessId() }.unwrap() as u32, pid);
    let value = unsafe { field.GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId) }.unwrap();
    let address = unsafe { value.CurrentValue() }.unwrap().to_string();
    assert!(
        address == url || address == url.trim_start_matches("http://"),
        "test address did not arrive: {address:?}"
    );
    backend
        .input
        .post(&[down("return"), up("return")], Mode::Drive, Some(target))
        .unwrap();
    assert!(page.join().unwrap(), "the browser did not request the local test page");
    let deadline = Instant::now() + Duration::from_secs(10);
    while !win::probe::title(window).contains("Freefall Browser Check") {
        assert!(
            Instant::now() < deadline,
            "the browser did not display the local test page"
        );
        std::thread::sleep(Duration::from_millis(50));
    }
}
