//! Windows 10 before 1903 has WGC but no HWND/HMONITOR interop. This
//! compatibility capture reads only a whole-screen-authorized monitor.

use std::ffi::c_void;

use windows::Win32::Graphics::Gdi::{
    BITMAPINFO, BITMAPINFOHEADER, BitBlt, CAPTUREBLT, CreateCompatibleDC, CreateDIBSection, DIB_RGB_COLORS, DeleteDC,
    DeleteObject, GdiFlush, GetDC, HDC, HGDIOBJ, ReleaseDC, SRCCOPY, SelectObject,
};

use crate::frame::Bgra;

struct ScreenDc(HDC);
impl Drop for ScreenDc {
    fn drop(&mut self) {
        unsafe { ReleaseDC(None, self.0) };
    }
}

struct MemoryDc(HDC);
impl Drop for MemoryDc {
    fn drop(&mut self) {
        unsafe {
            let _ = DeleteDC(self.0);
        }
    }
}

struct Dib(HGDIOBJ);
impl Drop for Dib {
    fn drop(&mut self) {
        unsafe {
            let _ = DeleteObject(self.0);
        }
    }
}

pub(super) fn grab(rect: [i32; 4]) -> Result<Bgra, String> {
    let [left, top, right, bottom] = rect;
    let width = right
        .checked_sub(left)
        .filter(|&n| n > 0)
        .ok_or("capture: invalid monitor width")?;
    let height = bottom
        .checked_sub(top)
        .filter(|&n| n > 0)
        .ok_or("capture: invalid monitor height")?;
    let size = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .filter(|&n| n <= isize::MAX as usize)
        .ok_or("capture: monitor is too large")?;
    if !super::monitor::session_unlocked() || !super::monitor::input_desktop_active() {
        return Err("capture: Windows desktop is locked or unavailable".into());
    }
    // SAFETY: each DC and bitmap is owned by a guard. The selected object is
    // restored before disposal, and the DIB's bytes are copied before it dies.
    unsafe {
        let screen = GetDC(None);
        if screen.is_invalid() {
            return Err("capture: legacy screen DC is unavailable".into());
        }
        let screen = ScreenDc(screen);
        let memory = CreateCompatibleDC(Some(screen.0));
        if memory.is_invalid() {
            return Err("capture: legacy memory DC is unavailable".into());
        }
        let memory = MemoryDc(memory);
        let info = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: width,
                biHeight: -height,
                biPlanes: 1,
                biBitCount: 32,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut pixels: *mut c_void = std::ptr::null_mut();
        let bitmap = CreateDIBSection(Some(screen.0), &info, DIB_RGB_COLORS, &mut pixels, None, 0)
            .map_err(|e| format!("capture: legacy DIB: {e}"))?;
        let bitmap = Dib(HGDIOBJ(bitmap.0));
        if pixels.is_null() {
            return Err("capture: legacy DIB has no pixels".into());
        }
        let previous = SelectObject(memory.0, bitmap.0);
        if previous.is_invalid() {
            return Err("capture: legacy DIB selection failed".into());
        }
        let copied = BitBlt(
            memory.0,
            0,
            0,
            width,
            height,
            Some(screen.0),
            left,
            top,
            SRCCOPY | CAPTUREBLT,
        );
        let flushed = GdiFlush().as_bool();
        let _ = SelectObject(memory.0, previous);
        copied.map_err(|e| format!("capture: legacy monitor: {e}"))?;
        if !flushed || !super::monitor::session_unlocked() || !super::monitor::input_desktop_active() {
            return Err("capture: Windows desktop changed during legacy capture".into());
        }
        let mut data = std::slice::from_raw_parts(pixels.cast::<u8>(), size).to_vec();
        for pixel in data.chunks_exact_mut(4) {
            pixel[3] = 255;
        }
        Ok(Bgra {
            width: width as u32,
            height: height as u32,
            data,
        })
    }
}
