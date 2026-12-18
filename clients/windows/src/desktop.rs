//! Windows 图形客户端的本机任务入口。每个进程只执行一次已授权的任务。

use std::cell::RefCell;
use std::collections::HashMap;
use std::io::{self, BufRead, Write};
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use freefall_client_core::protocol::{BrainEvent, ConfirmRequest, Mode, Point, SafetyStarted, Target, WireCommand};
use freefall_client_core::runner::{self, Args, FAKE_TARGET, RunHooks};
use freefall_client_core::safety::Decision;
use freefall_client_core::session::Client;
use freefall_client_core::transport::Transport;
use serde::Deserialize;
use serde_json::{Value, json};

use crate::win::monitor::{Monitor, ensure_observable, session_unlocked, user_input_count};
use crate::win::probe::{WindowIdentity, foreground_identity, point_identity, raw_windows};
use crate::winlist::RawWindow;
use crate::{CLIENT_NAME, brain, win};

const POLL: Duration = Duration::from_millis(50);
const WINDOW_CAPTURE_RETRY: Duration = Duration::from_secs(5);

fn temporary_window_capture_error(error: &str) -> bool {
    // A window enumerated for private capture can disappear or be recreated
    // before Windows.Graphics.Capture creates its item (E_INVALIDARG).
    error.starts_with("capture: window item:") && error.contains("0x80070057")
}

fn action_label(line: &str) -> &'static str {
    // The verb describes the action without retaining typed text or URLs in
    // the conversation's execution log.
    match line.split_whitespace().next().unwrap_or("") {
        "open" => "打开应用或页面",
        "click" | "double" | "el_press" => "点击界面",
        "move" => "移动指针",
        "drag" => "拖动",
        "scroll" => "滚动页面",
        "type" | "el_set" => "输入内容",
        "press" | "hold" | "release" => "键盘或鼠标操作",
        "el_focus" => "定位输入控件",
        "inspect" | "point" => "观察画面",
        "wait" => "等待界面响应",
        "done" | "say" | "note" => "整理任务反馈",
        _ => "处理任务",
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
enum ControlMessage {
    Task {
        text: String,
        #[serde(default)]
        context: String,
    },
    Answer {
        id: String,
        approved: bool,
    },
    Pause,
    Resume,
    Stop,
}

#[derive(Default)]
struct Controls {
    /// 读管道的线程立即关闭执行边界，正在分段输入的线程无需等到下一次协议轮询。
    inhibit: Arc<AtomicBool>,
    stopped: Mutex<bool>,
}

impl Controls {
    fn stop(&self) {
        let mut stopped = self.stopped.lock().expect("停止状态锁");
        self.inhibit.store(true, Ordering::Release);
        *stopped = true;
    }

    fn try_resume(&self) -> bool {
        let stopped = self.stopped.lock().expect("停止状态锁");
        if *stopped {
            return false;
        }
        self.inhibit.store(false, Ordering::Release);
        true
    }

    fn stopped(&self) -> bool {
        *self.stopped.lock().expect("停止状态锁")
    }
}

fn control_pipe(controls: Arc<Controls>) -> Receiver<ControlMessage> {
    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        for line in io::stdin().lock().lines() {
            let Ok(line) = line else { break };
            let Ok(message) = serde_json::from_str::<ControlMessage>(&line) else {
                break;
            };
            match message {
                ControlMessage::Stop => controls.stop(),
                ControlMessage::Pause => controls.inhibit.store(true, Ordering::Release),
                _ => {}
            }
            if tx.send(message).is_err() || controls.stopped() {
                break;
            }
        }
        // GUI 关闭或通道数据损坏时停止，避免无人可控的后台任务继续。
        controls.stop();
    });
    rx
}

fn emit(value: Value) -> Result<(), String> {
    let mut out = io::stdout().lock();
    writeln!(out, "{value}")
        .and_then(|_| out.flush())
        .map_err(|e| format!("桌面输出通道不可用：{e}"))
}

fn status(state: &str, message: &str) -> Result<(), String> {
    emit(json!({"type":"status", "state":state, "message":message}))
}

fn arguments(args: &[String]) -> Result<(Args, Option<String>), String> {
    let mut shared = Vec::new();
    let mut provider = None;
    let mut args = args.iter();
    while let Some(arg) = args.next() {
        if arg == "--provider" {
            let spec = args.next().ok_or("请指定 vendor:model 格式的模型")?;
            if provider.is_some() || !spec.contains(':') {
                return Err("请指定一个 vendor:model 格式的模型".into());
            }
            provider = Some(spec.clone());
        } else {
            shared.push(arg.clone());
        }
    }
    Ok((runner::parse_desktop_args(&shared)?, provider))
}

pub fn main(args: &[String]) -> i32 {
    let controls = Arc::new(Controls::default());
    let rx = control_pipe(controls.clone());
    let outcome = arguments(args).and_then(|(args, provider)| run(args, provider.as_deref(), &controls, &rx));
    let (state, message, code) = match outcome {
        _ if controls.stopped() => ("stopped", "已停止", 0),
        Ok(End::Stopped) => ("stopped", "已停止", 0),
        Ok(End::Done) => ("done", "Brain 已结束任务，请查看回复及执行日志", 0),
        Ok(End::NeedsInput) => ("needs_input", "Brain 正等待补充信息，请查看模型回复", 0),
        Err(e) => {
            if let Err(output_error) = emit(json!({"type":"error", "message":e})) {
                eprintln!("{output_error}");
            }
            ("failed", "任务执行失败", 1)
        }
    };
    if let Err(e) = status(state, message) {
        eprintln!("{e}");
        return 1;
    }
    code
}

#[derive(Debug, Eq, PartialEq)]
enum End {
    Done,
    NeedsInput,
    Stopped,
}

fn consent(
    scope: &str,
    message: &str,
    controls: &Controls,
    rx: &Receiver<ControlMessage>,
    mut monitor_stopped: impl FnMut() -> Result<bool, String>,
) -> Result<bool, String> {
    let id = format!("consent-{scope}");
    emit(json!({"type":"consent", "scope":scope, "id":id, "message":message}))?;
    while !controls.stopped() && !monitor_stopped()? {
        match rx.recv_timeout(POLL) {
            Ok(ControlMessage::Answer { id: answer, approved }) if id == answer => {
                return Ok(approved && !controls.inhibit.load(Ordering::Acquire) && !monitor_stopped()?);
            }
            Ok(ControlMessage::Stop) | Err(RecvTimeoutError::Disconnected) => break,
            _ => {}
        }
    }
    Ok(false)
}

fn run(
    mut args: Args,
    provider: Option<&str>,
    controls: &Controls,
    rx: &Receiver<ControlMessage>,
) -> Result<End, String> {
    let (text, context) = match rx.recv() {
        Ok(ControlMessage::Task { text, context }) if !text.trim().is_empty() => (text, context),
        Ok(ControlMessage::Stop) | Err(_) => return Ok(End::Stopped),
        _ => return Err("缺少本次任务指令".into()),
    };
    if context.chars().count() > 2000 {
        return Err("会话上下文超过允许长度".into());
    }
    status("start", "正在准备 Windows 会话")?;
    if let Some(build) = win::system_build() {
        emit(json!({"type":"log", "message":format!("Windows 内部版本：{build}")}))?;
    }
    if !args.mode.posts_nothing()
        && !args.task_auto
        && !consent(
            "drive",
            "允许 Freefall 为本次任务操作鼠标和键盘？可连按两次 Esc 或点击紧急停止。",
            controls,
            rx,
            || Ok(false),
        )?
    {
        return Ok(End::Stopped);
    }
    let exe = std::env::current_exe().map_err(|e| format!("无法定位 Windows 客户端：{e}"))?;
    let ensured = brain::ensure_desktop(&args.brain, &exe, provider, || !controls.stopped())?;
    // 守卫必须覆盖整个会话。离开作用域时关闭该任务启动的 Brain。
    let mut started = ensured.started;
    args.brain = ensured.url;
    let result = run_session(&args, &text, &context, ensured.owner_token, controls, rx);
    result.map_err(|e| {
        started
            .as_mut()
            .and_then(|brain| brain.exited())
            .map_or(e.clone(), |reason| format!("{e}\n{reason}"))
    })
}

fn run_session(
    args: &Args,
    text: &str,
    context: &str,
    owner_token: Option<String>,
    controls: &Controls,
    rx: &Receiver<ControlMessage>,
) -> Result<End, String> {
    if controls.stopped() {
        return Ok(End::Stopped);
    }
    win::init()?;
    let target = args.private.as_deref().map(win::find_target).transpose()?;
    let (backends, compatible) =
        win::backends_with_inhibit(target, args.mode == Mode::Background, controls.inhibit.clone())?;
    emit(
        json!({"type":"log", "message":if compatible { "屏幕采集：Windows 兼容采集（GDI）" } else { "屏幕采集：Windows 图形捕获（WGC）" }}),
    )?;
    let monitor = Monitor::start()?;
    let mut hooks = RunHooks {
        target: target.unwrap_or(FAKE_TARGET),
        user_events: Box::new(move || monitor.drain()),
        consent: None,
        owner_token,
    };
    let mut client = runner::connect(CLIENT_NAME, args, backends, &mut hooks, true)?;
    if !args.mode.posts_nothing() && client.cfg.owner_token.is_none() {
        return Err("当前 Brain 的身份无法验证。实际操作需要从安装版启动，或指定项目的 FREEFALL_PYTHON".into());
    }
    let created = client.start(Duration::from_secs(5))?;
    let recipients = runner::screen_recipients(args, &created);
    let recipients = if recipients.is_empty() {
        "本机 Brain".into()
    } else {
        recipients.join("、")
    };
    let scope = match &args.private {
        Some(app) => format!("{app} 的窗口及其可访问内容"),
        None => "主显示器的画面".into(),
    };
    let endpoints = match &created.screen_hosts {
        Some(hosts) => [("planner", "模型端点"), ("decider", "安全检查端点")]
            .iter()
            .filter_map(|(role, label)| hosts.get(*role).map(|host| format!("{label} {host}")))
            .collect::<Vec<_>>()
            .join("，"),
        None => "当前 Brain 未报告实际模型端点，请在授权前核对其配置".into(),
    };
    let identity = if client.cfg.owner_token.is_none() {
        "\n当前本机 Brain 的身份未经验证。"
    } else {
        ""
    };
    let instruction_scope = if context.is_empty() {
        "任务指令"
    } else {
        "任务指令及本会话最近的消息和回复"
    };
    let (consent_scope, message) = if args.task_auto {
        (
            "task_auto",
            format!(
                "允许 Freefall 在本次任务中全自动操作鼠标和键盘，并将{scope}和{instruction_scope}发送给 {recipients} 吗？\n本次任务的风险确认合并授权，包括关闭窗口、发送与删除等可确认操作。系统禁止的操作仍会拒绝。可连按两次 Esc 或点击紧急停止。\n{endpoints}{identity}"
            ),
        )
    } else {
        (
            "screen",
            format!(
                "允许将{scope}和{instruction_scope}发送给 {recipients} 吗？授权仅用于本次任务。\n{endpoints}{identity}"
            ),
        )
    };
    if !consent(consent_scope, &message, controls, rx, || {
        client.poll_user()?;
        Ok(client.stopped())
    })? {
        return Ok(End::Stopped);
    }
    let mut frames = DesktopFrames::new(args.mode);
    let first_frame_deadline = Instant::now() + Duration::from_secs(5);
    loop {
        if controls.stopped() || client.poll_user()? == Decision::KillAll {
            return Ok(End::Stopped);
        }
        if frames.capture(&mut client, controls)? {
            break;
        }
        if Instant::now() >= first_frame_deadline {
            return Err("未取得授权范围内的第一帧，任务未提交".into());
        }
        std::thread::sleep(POLL);
    }
    if controls.stopped() || client.poll_user()? == Decision::KillAll {
        return Ok(End::Stopped);
    }
    if !context.is_empty() {
        client.send_memory(context)?;
    }
    client.send_text(text)?;
    status(
        "running",
        if args.task_auto {
            "本次全自动任务授权已生效，已向 Brain 提交任务"
        } else {
            "屏幕授权已生效，已向 Brain 提交任务"
        },
    )?;
    let outcome = task_loop(&mut client, frames, controls, rx, Duration::from_secs(args.seconds));
    client.release_input();
    if client.log.iter().any(|entry| entry.starts_with("release failed:")) {
        emit(json!({"type":"error", "message":"Windows 未确认已释放所有输入，请检查当前键盘和鼠标状态"}))?;
    }
    outcome
}

#[derive(Clone, Copy, PartialEq, Eq)]
struct FrameDestination {
    foreground: WindowIdentity,
    user_inputs: u64,
}

impl FrameDestination {
    fn current() -> Option<Self> {
        Some(Self {
            foreground: foreground_identity()?,
            user_inputs: user_input_count(),
        })
    }
}

struct DesktopFrames {
    mode: Mode,
    panel_pid: Option<u32>,
    windows: Rc<RefCell<HashMap<u32, FrameDestination>>>,
    layouts: HashMap<u32, Vec<RawWindow>>,
    capture_retry: Option<(Instant, String)>,
}

impl DesktopFrames {
    fn new(mode: Mode) -> Self {
        let panel_pid = std::env::var("FREEFALL_DESKTOP_GUI_PID")
            .ok()
            .and_then(|pid| pid.parse().ok());
        Self {
            mode,
            panel_pid,
            windows: Rc::new(RefCell::new(HashMap::new())),
            layouts: HashMap::new(),
            capture_retry: None,
        }
    }

    fn capture<T: Transport>(&mut self, client: &mut Client<T>, controls: &Controls) -> Result<bool, String> {
        if !session_unlocked() {
            return Err("Windows 桌面已锁定、断开或暂时无法确认解锁状态".into());
        }
        let before = FrameDestination::current();
        if before.is_some_and(|window| Some(window.foreground.pid) == self.panel_pid) {
            // 图形面板可能包含用户配置和日志，不作为模型的任务目标。
            return Ok(false);
        }
        if self.mode == Mode::Drive {
            if let Err(error) = ensure_observable() {
                if error.starts_with("interrupted: the window cannot be observed by the input hooks") {
                    return self.retry_capture(error, "当前窗口权限或焦点暂时无法核验，等待稳定后重新观察");
                }
                return Err(error);
            }
            if before.is_none() {
                return self.retry_capture(
                    "interrupted: Windows 前台窗口身份暂时无法核验".into(),
                    "前台窗口正在切换，等待稳定后重新观察",
                );
            }
        }
        let layout = if self.mode.posts_nothing() {
            Vec::new()
        } else {
            raw_windows()
        };
        let captured = client.capture_once_with(|| {
            // 只发送抓取期间前台和用户输入计数均保持一致的 Drive 画面。
            // 网络发送期间若再有变化，派发时比较这份已核验的快照即可。
            !controls.inhibit.load(Ordering::Acquire)
                && session_unlocked()
                && !foreground_identity().is_some_and(|window| Some(window.pid) == self.panel_pid)
                && (self.mode != Mode::Drive || FrameDestination::current() == before)
        });
        let sent = match captured {
            Ok(sent) => sent,
            Err(error) if temporary_window_capture_error(&error) => {
                // Never let a command use the old private screenshot while
                // a window is changing. The next capture re-enumerates every
                // bound window, with privacy and ownership checks intact.
                return self.retry_capture(error, "目标窗口短暂无法抓取，正在重新观察画面");
            }
            Err(error) => return Err(error),
        };
        if sent {
            self.capture_retry = None;
        } else if let Some((since, error)) = &self.capture_retry
            && since.elapsed() >= WINDOW_CAPTURE_RETRY
        {
            return Err(error.clone());
        }
        let mut windows = self.windows.borrow_mut();
        windows.retain(|id, _| client.retains_frame(*id));
        self.layouts.retain(|id, _| client.retains_frame(*id));
        if sent && let (Some(id), Some(window)) = (client.latest_frame_seq(), before) {
            windows.insert(id, window);
            self.layouts.insert(id, layout);
        }
        Ok(sent)
    }

    fn retry_capture(&mut self, error: String, message: &str) -> Result<bool, String> {
        self.windows.borrow_mut().clear();
        self.layouts.clear();
        if self.capture_retry.is_none() {
            emit(json!({"type":"log", "message":message}))?;
        }
        let (since, last_error) = self
            .capture_retry
            .get_or_insert_with(|| (Instant::now(), error.clone()));
        *last_error = error;
        if since.elapsed() < WINDOW_CAPTURE_RETRY {
            Ok(false)
        } else {
            Err(last_error.clone())
        }
    }
}

/// 批准对应单个命令。快照同时校验顶层窗口和窗口所属进程的创建时间。
struct Destination {
    cmd_id: String,
    foreground: WindowIdentity,
    point: Option<PointDestination>,
    target: Option<Target>,
    frame_seq: Option<u32>,
    panel_pid: Option<u32>,
}

struct PointDestination {
    position: (f64, f64),
    window: WindowIdentity,
    stack: Vec<(isize, u32, [i32; 4])>,
}

/// 从抓帧时的 Z 顺序提取同一物理点的窗口栈，检测未抢占前台的覆盖窗口。
fn point_stack(windows: &[RawWindow], (x, y): (f64, f64), panel_pid: Option<u32>) -> Vec<(isize, u32, [i32; 4])> {
    windows
        .iter()
        .filter(|window| {
            let [left, top, right, bottom] = window.bounds.map(f64::from);
            window.on_screen()
                && !(Some(window.pid) == panel_pid && window.tool && window.click_through_overlay)
                && x >= left
                && x < right
                && y >= top
                && y < bottom
        })
        .map(|window| (window.hwnd, window.pid, window.bounds))
        .collect()
}

impl Destination {
    fn snapshot<T: Transport>(
        client: &Client<T>,
        request: &ConfirmRequest,
        preview: Option<&SafetyStarted>,
        frames: &DesktopFrames,
    ) -> Result<Self, &'static str> {
        ensure_observable().map_err(|_| "unobservable")?;
        let cmd_id = request.cmd_id.clone().ok_or("invalid_confirmation")?;
        let current = FrameDestination::current().ok_or("unobservable")?;
        let foreground = current.foreground;
        if Some(foreground.pid) == frames.panel_pid {
            return Err("unobservable");
        }
        let preview = preview.filter(|preview| preview.cmd_id == cmd_id);
        let target = preview.and_then(|preview| preview.target);
        let frame_seq = preview.and_then(|preview| preview.frame_seq);
        // 键盘预览没有坐标，仍要与本轮感知的前台及用户输入计数一致。
        let seen = frame_seq
            .or_else(|| client.latest_frame_seq())
            .ok_or("invalid_confirmation")?;
        if frames.windows.borrow().get(&seen) != Some(&current) {
            return Err("stale_target");
        }
        let point = match target {
            Some(target) => {
                let position = client
                    .map_point(frame_seq.ok_or("invalid_confirmation")?, target.x, target.y)
                    .ok_or("stale_target")?;
                let stack = point_stack(
                    frames.layouts.get(&seen).ok_or("stale_target")?,
                    position,
                    frames.panel_pid,
                );
                if stack != point_stack(&raw_windows(), position, frames.panel_pid) {
                    return Err("stale_target");
                }
                Some(PointDestination {
                    position,
                    stack,
                    window: point_identity(position.0, position.1).ok_or("unobservable")?,
                })
            }
            None => None,
        };
        Ok(Self {
            cmd_id,
            foreground,
            point,
            target,
            frame_seq: Some(seen),
            panel_pid: frames.panel_pid,
        })
    }

    fn check(&self) -> bool {
        ensure_observable().is_ok()
            && foreground_identity() == Some(self.foreground)
            && self.point.as_ref().is_none_or(|point| {
                point_identity(point.position.0, point.position.1) == Some(point.window)
                    && point_stack(&raw_windows(), point.position, self.panel_pid) == point.stack
            })
    }

    fn matches(&self, command: &WireCommand) -> bool {
        self.target == command.target && self.frame_seq == command.frame_seq.or(command.seq) && self.check()
    }
}

struct Pending {
    id: String,
    deadline: Instant,
    destination: Destination,
}

fn close_prompt(id: &str) -> Result<(), String> {
    emit(json!({"type":"confirm_closed", "id":id}))
}

fn cursor() -> Result<Point, String> {
    use windows::Win32::Foundation::POINT;
    use windows::Win32::UI::WindowsAndMessaging::GetCursorPos;

    let mut point = POINT::default();
    // 安全性：只读取系统光标位置，Windows 将结果写入有效 POINT 缓冲区。
    unsafe { GetCursorPos(&mut point) }.map_err(|e| format!("无法读取当前光标位置：{e}"))?;
    Ok(Point {
        x: point.x.into(),
        y: point.y.into(),
    })
}

fn reply<T: Transport>(
    client: &mut Client<T>,
    pending: Pending,
    wanted: bool,
    controls: &Controls,
    confirmations: &mut HashMap<String, Option<Destination>>,
) -> Result<(), String> {
    let wanted = wanted
        && !controls.inhibit.load(Ordering::Acquire)
        && Instant::now() < pending.deadline
        && pending.destination.check();
    if client.reply_confirmation(&pending.id, wanted)? {
        confirmations.insert(pending.destination.cmd_id.clone(), Some(pending.destination));
        emit(json!({"type":"log", "message":"已收到单次批准，派发前会再次核验目标"}))?;
    } else {
        emit(json!({"type":"log", "message":"该高风险操作未获准执行"}))?;
    }
    close_prompt(&pending.id)
}

fn task_loop<T: Transport>(
    client: &mut Client<T>,
    mut frames: DesktopFrames,
    controls: &Controls,
    rx: &Receiver<ControlMessage>,
    budget: Duration,
) -> Result<End, String> {
    let confirmations = Rc::new(RefCell::new(HashMap::<String, Option<Destination>>::new()));
    let guard = confirmations.clone();
    let inhibit = controls.inhibit.clone();
    let snapshots = frames.windows.clone();
    let mode = frames.mode;
    let panel_pid = frames.panel_pid;
    client.set_command_guard(Box::new(move |command| {
        if inhibit.load(Ordering::Acquire) {
            return Err("paused_target".into());
        }
        // 已确认的命令仅可消费一次。同一命令迟到、重复、被拒绝或已撤销均不可派发。
        if let Some(approval) = guard.borrow_mut().get_mut(&command.cmd_id) {
            return if approval.take().is_some_and(|dest| dest.matches(command)) {
                Ok(())
            } else {
                Err("stale_target".into())
            };
        }
        if mode == Mode::Drive {
            let seen = command.frame_seq.or(command.seq);
            let current = FrameDestination::current();
            if current.is_none_or(|window| Some(window.foreground.pid) == panel_pid)
                || seen.and_then(|id| snapshots.borrow().get(&id).copied()) != current
            {
                return Err("stale_target".into());
            }
        }
        Ok(())
    }));

    let start = Instant::now();
    let mut last_frame = start;
    let mut preview = None;
    let mut pending: Option<Pending> = None;
    let mut paused = false;
    let mut task_id = None;
    let mut command_labels = HashMap::new();
    while start.elapsed() < budget {
        let decision = client.poll_user()?;
        if controls.stopped() || client.stopped() || decision == Decision::Interrupt {
            return Ok(End::Stopped);
        }
        if pending.as_ref().is_some_and(|ask| Instant::now() >= ask.deadline) {
            reply(
                client,
                pending.take().expect("确认已超时"),
                false,
                controls,
                &mut confirmations.borrow_mut(),
            )?;
        }
        for event in rx.try_iter() {
            if controls.stopped() {
                return Ok(End::Stopped);
            }
            match event {
                ControlMessage::Pause if !paused => {
                    frames.capture_retry = None;
                    paused = true;
                    client.set_paused(true);
                    client.notify_frame_hold(true, cursor()?)?;
                    if let Some(ask) = pending.take() {
                        reply(client, ask, false, controls, &mut confirmations.borrow_mut())?;
                    }
                    // 撤销尚未派发的批准，下次看到同编号命令时拒绝执行。
                    confirmations
                        .borrow_mut()
                        .values_mut()
                        .for_each(|approval| *approval = None);
                    status("paused", "暂停期间不采集新画面")?;
                }
                ControlMessage::Resume if paused => {
                    if !controls.try_resume() {
                        return Ok(End::Stopped);
                    }
                    paused = false;
                    client.set_paused(false);
                    client.notify_frame_hold(false, cursor()?)?;
                    let deadline = Instant::now() + WINDOW_CAPTURE_RETRY;
                    loop {
                        if controls.stopped() || client.poll_user()? == Decision::KillAll {
                            return Ok(End::Stopped);
                        }
                        if frames.capture(client, controls)? {
                            break;
                        }
                        if Instant::now() >= deadline {
                            return Err("恢复时无法取得新的授权画面".into());
                        }
                        std::thread::sleep(POLL);
                    }
                    client.discard_waiting_commands()?;
                    last_frame = Instant::now();
                    status("running", "已根据新画面恢复任务")?;
                }
                ControlMessage::Answer { id, approved: wanted } if pending.as_ref().is_some_and(|ask| ask.id == id) => {
                    reply(
                        client,
                        pending.take().expect("当前确认 ID"),
                        wanted,
                        controls,
                        &mut confirmations.borrow_mut(),
                    )?;
                }
                ControlMessage::Stop => return Ok(End::Stopped),
                _ => {}
            }
        }
        match client.pump(POLL)? {
            Some(BrainEvent::Commands(batch)) => {
                for command in batch.cmds {
                    command_labels.insert(command.cmd_id, action_label(&command.line));
                }
            }
            Some(BrainEvent::SafetyStarted(event)) => preview = Some(event),
            Some(BrainEvent::SafetyFinished(event)) if event.withdrawn => {
                confirmations.borrow_mut().insert(event.cmd_id, None);
                let message = if event.reason.as_deref() == Some("stale_target") {
                    "批准后目标画面发生变化，旧操作已撤回，等待重新观察"
                } else {
                    "未派发的操作已撤回"
                };
                emit(json!({"type":"log", "message":message}))?;
            }
            Some(BrainEvent::ConfirmRequest(request)) if client.awaiting_confirmation(&request.confirm_id) => {
                if let Some(id) = &request.cmd_id {
                    confirmations.borrow_mut().insert(id.clone(), None);
                }
                let deadline = Duration::try_from_secs_f64(request.countdown_s)
                    .ok()
                    .and_then(|duration| Instant::now().checked_add(duration));
                match (
                    Destination::snapshot(client, &request, preview.as_ref(), &frames),
                    deadline,
                ) {
                    (Ok(destination), Some(deadline)) => {
                        emit(
                            json!({"type":"confirm", "id":request.confirm_id, "message":request.summary, "countdown_s":request.countdown_s}),
                        )?;
                        pending = Some(Pending {
                            id: request.confirm_id,
                            deadline,
                            destination,
                        });
                    }
                    (Err("stale_target"), Some(_)) if !controls.inhibit.load(Ordering::Acquire) => {
                        client.reject_stale_confirmation(&request.confirm_id)?;
                        emit(json!({"type":"log", "message":"确认前发现目标画面已变化，已拒绝旧操作并等待重新规划"}))?;
                    }
                    _ => {
                        client.reply_confirmation(&request.confirm_id, false)?;
                        emit(json!({"type":"log", "message":"无法核验确认目标，已拒绝该操作"}))?;
                    }
                }
            }
            Some(BrainEvent::Say(say)) => emit(json!({"type":"reply", "message":say.text}))?,
            Some(BrainEvent::Error(error)) => {
                emit(json!({"type":"error", "message":error.message}))?;
                if matches!(error.code.as_str(), "missing_key" | "dry_run_only" | "bad_task_event") {
                    return Err("Brain 未接受该任务".into());
                }
            }
            Some(BrainEvent::TaskUpdated(task)) => {
                let id = task_id.get_or_insert(task.task_id.clone());
                if task.task_id == *id && !client.stopped() {
                    if task.state == "done" {
                        if let Some(summary) = task.notes.last() {
                            emit(json!({"type":"reply", "message":summary}))?;
                        }
                    }
                    match task.state.as_str() {
                        "done" if task.outcome.as_deref() == Some("needs_input") => return Ok(End::NeedsInput),
                        "done" => return Ok(End::Done),
                        "stopped" => return Err("Brain 已停止任务，请查看执行日志".into()),
                        _ => {}
                    }
                }
            }
            _ => {}
        }
        for (index, result) in client.results.drain(..).enumerate() {
            let action = command_labels.remove(&result.cmd_id).unwrap_or("处理任务");
            let id = if result
                .cmd_id
                .bytes()
                .all(|c| c.is_ascii_digit() || c == b'c' || c == b'_')
            {
                result.cmd_id
            } else {
                format!("本批第 {} 步", index + 1)
            };
            let via = result.observed.as_ref().and_then(|details| details["via"].as_str());
            let state = match (result.ok, via) {
                (false, _) => match result.error.as_deref().and_then(|e| e.split(':').next()) {
                    Some("open_not_found") => "未执行：应用名称未在系统目录找到",
                    Some("open_ambiguous") => "未执行：应用名称不唯一",
                    Some("stale_target") => "未执行：目标窗口或画面已变化",
                    Some("no_frame_mapping") => "未执行：目标画面已过期",
                    Some("paused_target") => "未执行：任务已暂停或正在停止",
                    Some("interrupted") => "未执行：桌面状态变化或执行已中断",
                    Some("off_target_window") => "未执行或已中断：操作期间目标窗口发生变化",
                    Some("input")
                        if result.error.as_deref() == Some("input: typed text did not arrive in the focused field") =>
                    {
                        "输入已发送，但文本回读不匹配"
                    }
                    Some("input") => "输入失败：Windows 未能完成或释放输入，请检查当前窗口",
                    _ => "未执行或未通过核验",
                },
                (true, Some("dry-run")) => "已预演",
                (true, Some("hid-events-uia-verified")) => "已回读核验输入",
                (true, Some("noop")) => "已处理反馈",
                (true, _) => "系统已接收操作",
            };
            emit(json!({"type":"log", "message":format!("{action} · {state} ({id})")}))?;
        }
        // 确认界面会覆盖工作窗口，等待期间不把它当作新的任务画面。
        if !paused && pending.is_none() && last_frame.elapsed() >= Duration::from_secs(1) {
            frames.capture(client, controls)?;
            last_frame = Instant::now();
        }
    }
    Err("等待任务结束超时".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn window_stack_ignores_only_our_click_through_takeover_decorations() {
        let make = |hwnd, pid, tool, click_through_overlay| RawWindow {
            hwnd,
            pid,
            tool,
            click_through_overlay,
            visible: true,
            bounds: [0, 0, 100, 100],
            ..Default::default()
        };
        let windows = vec![
            make(1, 10, true, true),
            make(2, 12, true, true),
            make(3, 10, true, false),
            make(4, 11, false, false),
        ];
        let stack = point_stack(&windows, (50.0, 50.0), Some(10));
        assert_eq!(
            stack.iter().map(|(hwnd, _, _)| *hwnd).collect::<Vec<_>>(),
            vec![2, 3, 4]
        );
    }

    #[test]
    fn only_transient_invalid_window_items_are_retried() {
        assert!(temporary_window_capture_error(
            "capture: window item: Could not capture the given window. (0x80070057) (class Chrome_WidgetWin_1)"
        ));
        assert!(!temporary_window_capture_error("capture: a window changed owner"));
        assert!(!temporary_window_capture_error(
            "capture: window item: Access denied. (0x80070005)"
        ));
        assert!(!temporary_window_capture_error(
            "capture: monitor item: Invalid argument. (0x80070057)"
        ));
    }

    #[test]
    fn labels_do_not_include_private_command_arguments() {
        assert_eq!(action_label("type \"private content\""), "输入内容");
        assert_eq!(action_label("open \"https://example.invalid\""), "打开应用或页面");
        assert_eq!(action_label("el_press #1"), "点击界面");
    }
}
