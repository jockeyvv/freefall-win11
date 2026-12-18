//! Windows.Graphics.Capture. Full screen (the default): one capture item for
//! the chosen monitor. Private mode (opt-in): one item per top-level window of
//! the bound app instance, composited on black; no window means no frame,
//! and a failed window capture means no frame (never a fallback to the
//! monitor). D3D11 staging readback, then JPEG through WIC.
//!
//! Capture sessions stay open between frames, so Windows keeps its yellow
//! capture border around what is being shared for the whole run: the
//! system's own live indicator, next to the client's disclosure line.

use std::collections::HashMap;
use std::time::{Duration, Instant};

use freefall_client_core::backend::{Capture, Frame};
use freefall_client_core::privacy::{CapturePlan, TargetBinding, WindowInfo};
use freefall_client_core::protocol::DisplayInfo;
use windows::Graphics::Capture::{Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession};
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Graphics::SizeInt32;
use windows::Win32::Foundation::{E_NOINTERFACE, E_NOTIMPL, HMODULE, LPARAM, RECT, REGDB_E_CLASSNOTREG};
use windows::Win32::Graphics::Direct3D::{D3D_DRIVER_TYPE, D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP};
use windows::Win32::Graphics::Direct3D11::{
    D3D11_CPU_ACCESS_READ, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_MAP_READ, D3D11_MAPPED_SUBRESOURCE,
    D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC, D3D11_USAGE_STAGING, D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext,
    ID3D11Multithread, ID3D11Texture2D,
};
use windows::Win32::Graphics::Dxgi::IDXGIDevice;
use windows::Win32::Graphics::Gdi::{EnumDisplayMonitors, GetMonitorInfoW, HDC, HMONITOR, MONITORINFO};
use windows::Win32::System::RemoteDesktop::ProcessIdToSessionId;
use windows::Win32::System::Threading::GetCurrentProcessId;
use windows::Win32::System::WinRT::Direct3D11::{CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess};
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;
use windows::Win32::UI::WindowsAndMessaging::MONITORINFOF_PRIMARY;
use windows::core::{BOOL, Interface};

use super::jpeg::Jpeg;
use super::probe;
use crate::frame::{self, Bgra, Layer};
use crate::winlist;

const FORMAT: DirectXPixelFormat = DirectXPixelFormat::B8G8R8A8UIntNormalized;
const FIRST_FRAME_WAIT: Duration = Duration::from_secs(2);

fn err(what: &'static str) -> impl Fn(windows::core::Error) -> String {
    move |e| format!("capture: {what}: {e}")
}

struct D3d {
    device: ID3D11Device,
    context: ID3D11DeviceContext,
    winrt: IDirect3DDevice,
}

impl D3d {
    fn new() -> Result<D3d, String> {
        Self::with_driver(D3D_DRIVER_TYPE_HARDWARE).or_else(|hardware_error| {
            Self::with_driver(D3D_DRIVER_TYPE_WARP)
                .map_err(|software_error| format!("{hardware_error}; WARP: {software_error}"))
        })
    }

    fn with_driver(driver: D3D_DRIVER_TYPE) -> Result<D3d, String> {
        let mut device: Option<ID3D11Device> = None;
        let mut context: Option<ID3D11DeviceContext> = None;
        // SAFETY: out pointers are valid for the call.
        unsafe {
            D3D11CreateDevice(
                None,
                driver,
                HMODULE::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                Some(&mut context),
            )
        }
        .map_err(err("D3D11 device"))?;
        let device = device.ok_or("capture: no D3D11 device")?;
        let context = context.ok_or("capture: no D3D11 context")?;
        // The frame pools are free-threaded: Windows uses this device from its
        // capture thread while ours copies and maps on the immediate context.
        // The immediate context is not thread-safe on its own.
        let guard: ID3D11Multithread = context.cast().map_err(err("D3D11 multithread"))?;
        // SAFETY: a valid context; the call only sets a flag.
        let _ = unsafe { guard.SetMultithreadProtected(true) };
        let dxgi: IDXGIDevice = device.cast().map_err(err("DXGI device"))?;
        // SAFETY: a valid DXGI device.
        let winrt: IDirect3DDevice = unsafe { CreateDirect3D11DeviceFromDXGIDevice(&dxgi) }
            .and_then(|i| i.cast())
            .map_err(err("WinRT device"))?;
        Ok(D3d { device, context, winrt })
    }

    fn read(&self, texture: &ID3D11Texture2D, size: SizeInt32) -> Result<Bgra, String> {
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        // SAFETY: valid out pointer; the staging texture is created, copied,
        // mapped and unmapped on this thread, and read only while mapped.
        unsafe {
            texture.GetDesc(&mut desc);
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
            desc.MiscFlags = 0;
            let mut staging: Option<ID3D11Texture2D> = None;
            self.device
                .CreateTexture2D(&desc, None, Some(&mut staging))
                .map_err(err("staging texture"))?;
            let staging = staging.ok_or("capture: no staging texture")?;
            self.context.CopyResource(&staging, texture);
            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            self.context
                .Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
                .map_err(err("map"))?;
            let w = (size.Width.max(1) as u32).min(desc.Width);
            let h = (size.Height.max(1) as u32).min(desc.Height);
            let pitch = mapped.RowPitch as usize;
            let row = w as usize * 4;
            // D3D11 guarantees `pitch` bytes per row except the last, which
            // may end right after its pixels: never claim more than that.
            let img = if mapped.pData.is_null() || h == 0 || row == 0 || pitch < row {
                Err("capture: short texture readback".into())
            } else {
                let len = pitch * (h as usize - 1) + row;
                let bytes = std::slice::from_raw_parts(mapped.pData as *const u8, len);
                Bgra::from_rows(w, h, pitch, bytes)
            };
            self.context.Unmap(&staging, 0);
            img
        }
    }
}

/// One open capture: an item (monitor or window), its frame pool and session,
/// and the last frame (Windows only sends a frame when something changed).
struct Stream {
    pool: Direct3D11CaptureFramePool,
    session: GraphicsCaptureSession,
    size: SizeInt32,
    last: Option<Bgra>,
}

impl Stream {
    fn open(d3d: &D3d, item: GraphicsCaptureItem) -> Result<Stream, String> {
        let size = item.Size().map_err(err("item size"))?;
        let pool =
            Direct3D11CaptureFramePool::CreateFreeThreaded(&d3d.winrt, FORMAT, 2, size).map_err(err("frame pool"))?;
        let session = pool.CreateCaptureSession(&item).map_err(err("session"))?;
        // Pointer position is reported separately. The approval dialog moves
        // the pointer, which must not change the pixels used to verify a target.
        if let Err(error) = session.SetIsCursorCaptureEnabled(false) {
            // Windows 10 1903/1909 has window/monitor capture, but not the
            // optional cursor toggle (added in 2004).
            if !matches!(error.code(), E_NOINTERFACE | E_NOTIMPL) {
                return Err(err("cursor capture")(error));
            }
        }
        session.StartCapture().map_err(err("start"))?;
        Ok(Stream {
            pool,
            session,
            size,
            last: None,
        })
    }

    /// The newest frame: drain what Windows queued, keep the last, read it
    /// back. Waits for the first frame; later, an unchanged screen reuses the
    /// previous one.
    fn latest(&mut self, d3d: &D3d) -> Result<&Bgra, String> {
        let deadline = Instant::now()
            + if self.last.is_none() {
                FIRST_FRAME_WAIT
            } else {
                Duration::ZERO
            };
        loop {
            let mut newest = None;
            while let Ok(f) = self.pool.TryGetNextFrame() {
                if let Some(old) = newest.replace(f) {
                    let _ = old.Close();
                }
            }
            if let Some(f) = newest {
                let content = f.ContentSize().map_err(err("content size"))?;
                if !frame::has_pixels(content.Width, content.Height) {
                    // A minimized or mid-resize window sends an empty frame:
                    // skip it (Recreate would fail with E_INVALIDARG) and keep
                    // the last frame, as for an unchanged screen.
                    let _ = f.Close();
                } else {
                    let surface = f.Surface().map_err(err("surface"))?;
                    let access: IDirect3DDxgiInterfaceAccess = surface.cast().map_err(err("surface access"))?;
                    // SAFETY: the surface wraps a D3D11 texture on our device.
                    let texture: ID3D11Texture2D = unsafe { access.GetInterface() }.map_err(err("texture"))?;
                    let img = d3d.read(&texture, content);
                    let _ = f.Close();
                    if content.Width != self.size.Width || content.Height != self.size.Height {
                        // The window or monitor changed size: new buffers for the next frames.
                        self.pool
                            .Recreate(&d3d.winrt, FORMAT, 2, content)
                            .map_err(err("recreate"))?;
                        self.size = content;
                    }
                    self.last = Some(img?);
                }
            }
            if self.last.is_some() || Instant::now() >= deadline {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        self.last
            .as_ref()
            .ok_or_else(|| "capture: Windows.Graphics.Capture sent no frame".into())
    }
}

impl Drop for Stream {
    fn drop(&mut self) {
        let _ = self.session.Close();
        let _ = self.pool.Close();
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
struct Monitor {
    handle: HMONITOR,
    /// `[left, top, right, bottom]`, physical pixels.
    rect: [i32; 4],
}

unsafe extern "system" fn collect_monitor(m: HMONITOR, _: HDC, _: *mut RECT, lparam: LPARAM) -> BOOL {
    // SAFETY: lparam is the &mut Vec<(HMONITOR, bool, RECT)> passed below.
    let out = unsafe { &mut *(lparam.0 as *mut Vec<(HMONITOR, bool, RECT)>) };
    let mut info = MONITORINFO {
        cbSize: size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    // SAFETY: valid monitor handle from the enumeration and a sized struct.
    if unsafe { GetMonitorInfoW(m, &mut info) }.as_bool() {
        out.push((m, info.dwFlags & MONITORINFOF_PRIMARY != 0, info.rcMonitor));
    }
    BOOL(1)
}

/// Monitors, the primary first: display 1 is the primary monitor.
fn monitors() -> Vec<Monitor> {
    let mut found: Vec<(HMONITOR, bool, RECT)> = Vec::new();
    // SAFETY: the callback only pushes into `found`, which outlives the call.
    let _ = unsafe { EnumDisplayMonitors(None, None, Some(collect_monitor), LPARAM(&mut found as *mut _ as isize)) };
    found.sort_by_key(|(_, primary, r)| (!primary, r.left, r.top));
    found
        .into_iter()
        .map(|(handle, _, r)| Monitor {
            handle,
            rect: [r.left, r.top, r.right, r.bottom],
        })
        .collect()
}

pub struct WinCapture {
    wgc: Option<WgcCapture>,
    jpeg: Jpeg,
    monitors: Vec<Monitor>,
    /// Private mode: the bound app instance. None: full screen only.
    target: Option<TargetBinding>,
}

struct WgcCapture {
    d3d: D3d,
    interop: IGraphicsCaptureItemInterop,
    /// Open streams: monitors keyed by -(display id), windows by HWND.
    streams: HashMap<isize, Stream>,
}

fn legacy_supported(private: bool, error: windows::core::HRESULT) -> bool {
    // An absent graphics API is a compatibility condition, not an explicit
    // access denial. A private capture must still use per-window graphics.
    !private && matches!(error, E_NOINTERFACE | E_NOTIMPL | REGDB_E_CLASSNOTREG)
}

impl WinCapture {
    pub fn new(target: Option<TargetBinding>) -> Result<WinCapture, String> {
        let mut session = 0u32;
        // SAFETY: a plain out-parameter call on this process's own id.
        let session = unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session) }
            .ok()
            .map(|_| session);
        if let Some(why) = frame::capture_unavailable(session, Ok(true)) {
            return Err(why);
        }
        let monitors = monitors();
        if monitors.is_empty() {
            return Err("capture: no monitor".into());
        }
        let build = super::system_build();
        let private = target.is_some();
        if private && build.is_some_and(|build| build < 18362) {
            return Err("capture: 此 Windows 版本不支持限定应用捕获，请将限定应用字段留空以使用全屏兼容采集，或更新至 Windows 10 1903 及更高版本。".into());
        }
        // Windows 10 versions before 1903 cannot create WGC items from a
        // monitor handle. Avoid even activating that API on these systems.
        let wgc = if build.is_some_and(|build| build < 18362) {
            None
        } else {
            Self::wgc(private, build, session)?
        };
        Ok(WinCapture {
            wgc,
            jpeg: Jpeg::new()?,
            monitors,
            target,
        })
    }

    pub fn is_legacy(&self) -> bool {
        self.wgc.is_none()
    }

    fn wgc(private: bool, build: Option<u32>, session: Option<u32>) -> Result<Option<WgcCapture>, String> {
        match GraphicsCaptureSession::IsSupported() {
            Ok(true) => {}
            // A display lacking the modern capture capability (e.g. older
            // graphics drivers or a remote desktop) can use GDI once the user
            // authorizes the full-screen capture. Explicit denial stays an error.
            Ok(false) if !private => return Ok(None),
            Err(error) if legacy_supported(private, error.code()) => return Ok(None),
            other => {
                let supported = other.map_err(|e| format!("{} ({:#010x})", e.message(), e.code().0));
                return Err(frame::capture_unavailable(session, supported).unwrap_or("capture: unavailable".into()));
            }
        }
        match windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>() {
            Ok(interop) => match D3d::new() {
                Ok(d3d) => Ok(Some(WgcCapture {
                    d3d,
                    interop,
                    streams: HashMap::new(),
                })),
                Err(error) if !private && !error.contains("0x80070005") => Ok(None),
                Err(error) => Err(error),
            },
            Err(error) if legacy_supported(private, error.code()) => Ok(None),
            Err(error) if error.code() == E_NOINTERFACE => {
                let version = build.map_or_else(|| "未知".into(), |build| build.to_string());
                Err(format!(
                    "capture: Windows build {version} 不支持指定窗口或显示器的捕获接口（{error}）。限定应用模式需要 Windows 10 1903（18362）或更高版本。"
                ))
            }
            Err(error) => Err(err("interop")(error)),
        }
    }

    /// Re-enumerate monitors and drop streams whose layout moved (#748).
    /// The session calls this at the top of every capture cycle, so
    /// bounds, the display list and the frame crop can never disagree
    /// with live window/input coordinates. Cheap (EnumDisplayMonitors
    /// only); a failed enumeration keeps the last known layout.
    fn refresh_layout(&mut self) {
        let fresh = monitors();
        if fresh.is_empty() {
            return;
        }
        let old_pairs: Vec<(isize, [i32; 4])> = self.monitors.iter().map(|m| (m.handle.0 as isize, m.rect)).collect();
        let new_pairs: Vec<(isize, [i32; 4])> = fresh.iter().map(|m| (m.handle.0 as isize, m.rect)).collect();
        if let Some(wgc) = &mut self.wgc {
            for key in winlist::stale_monitor_keys(&old_pairs, &new_pairs) {
                wgc.streams.remove(&key);
            }
        }
        self.monitors = fresh;
    }

    fn monitor_stream(&mut self, display: u32) -> Result<(&Bgra, [i32; 4]), String> {
        self.refresh_layout();
        let m = *self
            .monitors
            .get(display.wrapping_sub(1) as usize)
            .ok_or("capture: unknown display")?;
        let key = -(display as isize);
        let wgc = self.wgc.as_mut().ok_or("capture: WGC monitor unavailable")?;
        if !wgc.streams.contains_key(&key) {
            // SAFETY: a monitor handle from EnumDisplayMonitors.
            let item: GraphicsCaptureItem =
                unsafe { wgc.interop.CreateForMonitor(m.handle) }.map_err(err("monitor item"))?;
            wgc.streams.insert(key, Stream::open(&wgc.d3d, item)?);
        }
        let img = wgc.streams.get_mut(&key).unwrap().latest(&wgc.d3d)?;
        Ok((img, m.rect))
    }

    fn window_image(&mut self, hwnd: isize) -> Result<&Bgra, String> {
        let wgc = self.wgc.as_mut().ok_or("capture: private capture requires WGC")?;
        if !wgc.streams.contains_key(&hwnd) {
            // SAFETY: a top-level window handle of the bound target, checked by the caller.
            let item: GraphicsCaptureItem =
                unsafe { wgc.interop.CreateForWindow(probe::hwnd(hwnd)) }.map_err(|error| {
                    format!(
                        "capture: window item: {error} (class {})",
                        probe::class_name(probe::hwnd(hwnd))
                    )
                })?;
            wgc.streams.insert(hwnd, Stream::open(&wgc.d3d, item)?);
        }
        wgc.streams.get_mut(&hwnd).unwrap().latest(&wgc.d3d)
    }

    fn encode(&self, img: Bgra, owner: Option<TargetBinding>) -> Result<Frame, String> {
        let img = frame::fit(img, frame::MAX_EDGE);
        Ok(Frame {
            jpeg: self.jpeg.encode(&img)?,
            width: img.width,
            height: img.height,
            owner,
        })
    }
}

fn intersect(a: [f64; 4], b: [f64; 4]) -> Option<[f64; 4]> {
    let x1 = a[0].max(b[0]);
    let y1 = a[1].max(b[1]);
    let x2 = (a[0] + a[2]).min(b[0] + b[2]);
    let y2 = (a[1] + a[3]).min(b[1] + b[3]);
    (x2 > x1 && y2 > y1).then_some([x1, y1, x2 - x1, y2 - y1])
}

impl Capture for WinCapture {
    fn refresh(&mut self) {
        self.refresh_layout();
    }

    fn displays(&self) -> Vec<DisplayInfo> {
        // Per-monitor DPI aware: points are physical pixels on Windows.
        self.monitors
            .iter()
            .enumerate()
            .map(|(i, m)| DisplayInfo {
                id: i as u32 + 1,
                width_pt: (m.rect[2] - m.rect[0]) as f64,
                height_pt: (m.rect[3] - m.rect[1]) as f64,
                scale: 1.0,
                origin: [m.rect[0] as f64, m.rect[1] as f64],
            })
            .collect()
    }

    fn display_bounds(&self, display: u32) -> Option<[f64; 4]> {
        // Layout is refreshed by the session (refresh()) before this read
        // each capture cycle; never the startup layout (#748).
        let m = self.monitors.get(display.checked_sub(1)? as usize)?;
        Some([
            m.rect[0] as f64,
            m.rect[1] as f64,
            (m.rect[2] - m.rect[0]) as f64,
            (m.rect[3] - m.rect[1]) as f64,
        ])
    }

    fn windows(&self) -> Vec<WindowInfo> {
        probe::windows().into_iter().map(|(_, w)| w).collect()
    }

    fn grab(&mut self, display: u32, plan: &CapturePlan) -> Result<Frame, String> {
        let Some(keep) = &plan.keep else {
            // Full screen: the monitor, cropped to the plan's region.
            if self.wgc.is_none() {
                if monitors() != self.monitors {
                    return Err("capture: monitor layout changed before legacy capture".into());
                }
                let monitor = self
                    .monitors
                    .get(display.wrapping_sub(1) as usize)
                    .ok_or("capture: unknown display")?;
                let img = super::legacy_capture::grab(monitor.rect)?;
                if monitors() != self.monitors {
                    return Err("capture: monitor layout changed during legacy capture".into());
                }
                let img = frame::crop(&img, [monitor.rect[0] as f64, monitor.rect[1] as f64], plan.region)?;
                return self.encode(img, None);
            }
            let (img, rect) = self.monitor_stream(display)?;
            let img = frame::crop(img, [rect[0] as f64, rect[1] as f64], plan.region)?;
            return self.encode(img, None);
        };
        // Private mode: only the bound instance's own windows, each from its
        // own capture item. Anything missing fails closed.
        let target = self.target.ok_or("capture: Private mode without a bound target")?;
        let windows = probe::windows();
        let order = winlist::paint_order(&windows, target);
        let mut wanted: Vec<(isize, [f64; 4], [f64; 4])> = Vec::new();
        for (hwnd, rect) in order {
            // The app the window belongs to (a Store app frame: the app, not the frame host).
            let (pid, _) = probe::owner_of(probe::hwnd(hwnd));
            if pid != target.pid || probe::start_time(pid) != Some(target.start_time) {
                return Err("capture: a window changed owner".into());
            }
            for k in keep {
                if let Some(part) = intersect(rect, *k) {
                    wanted.push((hwnd, rect, part));
                }
            }
        }
        if wanted.is_empty() {
            return Err("capture: no window of the target app on screen".into());
        }
        // Close streams of windows that are gone; the monitor streams stay.
        let live: Vec<isize> = wanted.iter().map(|(h, _, _)| *h).collect();
        self.wgc
            .as_mut()
            .ok_or("capture: private capture requires WGC")?
            .streams
            .retain(|k, _| *k < 0 || live.contains(k));
        let mut images: Vec<(Bgra, [f64; 4], [f64; 4])> = Vec::new();
        for (hwnd, rect, part) in wanted {
            let img = self.window_image(hwnd)?.clone();
            // Checked again after the read: a Store frame can be handed to
            // another app between the check above and the capture. Its pixels
            // are dropped, never composited.
            let (pid, _) = probe::owner_of(probe::hwnd(hwnd));
            if pid != target.pid || probe::start_time(pid) != Some(target.start_time) {
                self.wgc
                    .as_mut()
                    .ok_or("capture: private capture requires WGC")?
                    .streams
                    .remove(&hwnd);
                continue;
            }
            images.push((img, rect, part));
        }
        if images.is_empty() {
            return Err("capture: no window of the target app on screen".into());
        }
        let layers: Vec<Layer> = images
            .iter()
            .map(|(image, rect, part)| Layer {
                image,
                origin: [rect[0], rect[1]],
                keep: *part,
            })
            .collect();
        let img = frame::composite(plan.region, &layers);
        self.encode(img, Some(target))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::Foundation::E_ACCESSDENIED;

    #[test]
    fn legacy_capture_only_for_pre_1903_full_screen_without_interop() {
        assert!(legacy_supported(false, E_NOINTERFACE));
        assert!(legacy_supported(false, E_NOTIMPL));
        assert!(legacy_supported(false, REGDB_E_CLASSNOTREG));
        assert!(!legacy_supported(true, E_NOINTERFACE));
        assert!(!legacy_supported(true, REGDB_E_CLASSNOTREG));
        assert!(!legacy_supported(false, E_ACCESSDENIED));
    }

    #[test]
    #[ignore = "requires a Windows graphics runtime"]
    fn software_d3d_capture_device_initializes() {
        super::super::init().unwrap();
        D3d::with_driver(D3D_DRIVER_TYPE_WARP).unwrap();
    }

    // Runs only on a deliberately unlocked interactive Windows desktop. No
    // pixels leave this process; exercise the actual DIB/readback/JPEG path.
    #[test]
    #[ignore = "requires an unlocked Windows desktop"]
    fn legacy_monitor_backend_captures_and_encodes() {
        super::super::init().unwrap();
        let mut capture = WinCapture {
            wgc: None,
            monitors: monitors(),
            jpeg: Jpeg::new().unwrap(),
            target: None,
        };
        let region = capture.display_bounds(1).unwrap();
        let frame = capture
            .grab(
                1,
                &CapturePlan {
                    region,
                    keep: None,
                    windows: None,
                },
            )
            .unwrap();
        assert_eq!(frame.owner, None);
        assert!(frame.width > 0 && frame.height > 0);
        assert!(frame.jpeg.starts_with(&[0xff, 0xd8]));
        assert!(
            capture
                .grab(
                    1,
                    &CapturePlan {
                        region,
                        keep: Some(vec![region]),
                        windows: Some(1)
                    }
                )
                .is_err()
        );
    }
}
