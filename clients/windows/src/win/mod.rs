//! The real Windows backends. Compiled on Windows only; every decision they
//! make lives in the OS-neutral modules next to this one, tested on any OS.

mod apps;
pub mod ax;
pub mod capture;
pub mod input;
pub mod jpeg;
mod legacy_capture;
pub mod monitor;
pub mod probe;

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use freefall_client_core::backend::Backends;
use freefall_client_core::privacy::TargetBinding;
use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoIncrementMTAUsage, CoInitializeEx};
use windows::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
use windows::Win32::System::Registry::{HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ, RegGetValueW};
use windows::Win32::UI::HiDpi::{
    DPI_AWARENESS_CONTEXT, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, PROCESS_PER_MONITOR_DPI_AWARE,
    SetProcessDpiAwareness,
};
use windows::core::{BOOL, s, w};

use crate::winlist;

/// The actual Windows build, independent of the executable's version manifest.
pub fn system_build() -> Option<u32> {
    let mut value = [0u16; 32];
    let mut bytes = size_of_val(&value) as u32;
    // SAFETY: a read-only query into a sized UTF-16 buffer.
    unsafe {
        RegGetValueW(
            HKEY_LOCAL_MACHINE,
            w!("SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion"),
            w!("CurrentBuildNumber"),
            RRF_RT_REG_SZ,
            None,
            Some(value.as_mut_ptr().cast()),
            Some(&mut bytes),
        )
        .ok()
        .ok()?;
    }
    let end = value.iter().position(|&c| c == 0)?;
    String::from_utf16(&value[..end]).ok()?.parse().ok()
}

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
        // The v2 function is absent on early Windows 10. Resolve it at
        // runtime, keeping the older physical-pixel awareness as a fallback.
        let v2 = GetModuleHandleW(w!("user32.dll"))
            .ok()
            .and_then(|module| GetProcAddress(module, s!("SetProcessDpiAwarenessContext")));
        let applied = v2.is_some_and(|address| {
            let set: unsafe extern "system" fn(DPI_AWARENESS_CONTEXT) -> BOOL = std::mem::transmute(address);
            set(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2).as_bool()
        });
        if !applied {
            let _ = SetProcessDpiAwareness(PROCESS_PER_MONITOR_DPI_AWARE);
        }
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
    backends_with_inhibit(target, background, Arc::new(AtomicBool::new(false))).map(|(backends, _)| backends)
}

/// 将客户端的暂停或急停状态传递给真实 Windows 执行层，执行中的输入也会读取该标记。
pub fn backends_with_inhibit(
    target: Option<TargetBinding>,
    background: bool,
    inhibit: Arc<AtomicBool>,
) -> Result<(Backends, bool), String> {
    let capture = capture::WinCapture::new(target)?;
    let legacy = capture.is_legacy();
    Ok((
        Backends {
            capture: Box::new(capture),
            ax: Box::new(ax::WinAx::with_inhibit(background, Arc::clone(&inhibit))?),
            input: Box::new(input::WinInput::with_inhibit(inhibit)),
            probe: Box::new(probe::WinProbe),
        },
        legacy,
    ))
}

fn ensure_action_allowed(inhibit: &AtomicBool) -> Result<(), String> {
    if inhibit.load(Ordering::Acquire) {
        return Err("interrupted: local pause or stop requested".into());
    }
    monitor::ensure_observable()
}
