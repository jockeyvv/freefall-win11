//! The real Windows backends. Compiled on Windows only; every decision they
//! make lives in the OS-neutral modules next to this one, tested on any OS.

mod apps;
pub mod ax;
pub mod capture;
pub mod input;
pub mod jpeg;
pub mod monitor;
pub mod probe;

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use freefall_client_core::backend::Backends;
use freefall_client_core::privacy::TargetBinding;
use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoIncrementMTAUsage, CoInitializeEx};
use windows::Win32::UI::HiDpi::{DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, SetProcessDpiAwarenessContext};

use crate::winlist;

/// Once per process, on the thread that runs the session: per-monitor DPI
/// awareness (every coordinate is a physical pixel) and a COM apartment.
pub fn init() -> Result<(), String> {
    // WinRT caches agile activation factories process-wide. Keep the MTA alive
    // until process exit even when successive session threads have terminated.
    static MTA: std::sync::OnceLock<Result<(), String>> = std::sync::OnceLock::new();
    MTA.get_or_init(|| unsafe { CoIncrementMTAUsage().map(|_| ()).map_err(|e| format!("COM MTA: {e}")) })
        .clone()?;
    // SAFETY: process-wide settings, called before any window or COM object.
    unsafe {
        // Fails when already set (by a manifest): fine either way.
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let hr = CoInitializeEx(None, COINIT_MULTITHREADED);
        if hr.is_err() {
            return Err(format!("COM: {}", windows::core::Error::from(hr)));
        }
    }
    Ok(())
}

/// The app instance for `--private NAME`: the process of the topmost visible
/// window whose executable is NAME.exe (a Store app's through its frame).
/// When none matches, the error lists the windows that were considered.
pub fn find_target(name: &str) -> Result<TargetBinding, String> {
    winlist::find_target_in(
        &probe::raw_windows(),
        name,
        &probe::memo_start_time(),
        &probe::image_path,
        &probe::title,
    )
}

/// Capture, UI Automation, input and the process probe. `target` is the
/// bound instance in Private mode; None for full screen.
pub fn backends(target: Option<TargetBinding>, background: bool) -> Result<Backends, String> {
    backends_with_inhibit(target, background, Arc::new(AtomicBool::new(false)))
}

/// 将客户端的暂停或急停状态传递给真实 Windows 执行层，执行中的输入也会读取该标记。
pub fn backends_with_inhibit(
    target: Option<TargetBinding>,
    background: bool,
    inhibit: Arc<AtomicBool>,
) -> Result<Backends, String> {
    Ok(Backends {
        capture: Box::new(capture::WinCapture::new(target)?),
        ax: Box::new(ax::WinAx::with_inhibit(background, Arc::clone(&inhibit))?),
        input: Box::new(input::WinInput::with_inhibit(inhibit)),
        probe: Box::new(probe::WinProbe),
    })
}

fn ensure_action_allowed(inhibit: &AtomicBool) -> Result<(), String> {
    if inhibit.load(Ordering::Acquire) {
        return Err("interrupted: local pause or stop requested".into());
    }
    monitor::ensure_observable()
}
