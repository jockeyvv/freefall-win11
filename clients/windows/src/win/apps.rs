//! 仅通过 Windows 应用目录识别已安装应用并请求打开。

use std::path::{Component, Path, Prefix};
use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::UI::Shell::{
    BHID_EnumItems, IEnumShellItems, IShellItem, SEE_MASK_FLAG_NO_UI, SEE_MASK_INVOKEIDLIST, SEE_MASK_NOASYNC,
    SHCreateItemFromParsingName, SHELLEXECUTEINFOW, SHGetIDListFromObject, SIGDN, SIGDN_NORMALDISPLAY,
    SIGDN_PARENTRELATIVEPARSING, ShellExecuteExW,
};
use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
use windows::core::{PCWSTR, w};

fn safe_id(name: &str) -> bool {
    !name.is_empty() && !name.chars().any(|ch| ch.is_control() || matches!(ch, '/' | '\\' | ':'))
}

/// System application names can differ between the model's language and
/// the Windows display language. Only match a registered AppsFolder ID.
fn builtin_id(requested: &str) -> Option<&'static str> {
    match requested.to_lowercase().as_str() {
        "file explorer" | "windows explorer" | "文件资源管理器" | "资源管理器" => {
            Some("Microsoft.Windows.Explorer")
        }
        "calculator" | "计算器" => Some("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
        "notepad" | "记事本" => Some("Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"),
        _ => None,
    }
}

fn matches_id(requested: &str, canonical_name: &str) -> bool {
    safe_id(canonical_name)
        && (requested.eq_ignore_ascii_case(canonical_name)
            || builtin_id(requested).is_some_and(|id| id.eq_ignore_ascii_case(canonical_name)))
}

fn matches_app(requested: &str, display_name: &str, canonical_name: &str) -> bool {
    requested.to_lowercase() == display_name.to_lowercase() || matches_id(requested, canonical_name)
}

fn item_name(item: &IShellItem, kind: SIGDN) -> Option<String> {
    // 安全性：名称缓冲由 Shell 以 COM 分配器返回，复制完成后释放。
    unsafe {
        let value = item.GetDisplayName(kind).ok()?;
        let result = value.to_string().ok();
        CoTaskMemFree(Some(value.0.cast()));
        result
    }
}

fn resolve(name: &str) -> Result<IShellItem, String> {
    let name = name.trim();
    if name.is_empty() || name.chars().any(char::is_control) {
        return Err("bad_command: open needs an installed application's name or ID".into());
    }
    // 安全性：使用固定 AppsFolder 标识符获取 COM 目录，不解析来自模型的路径或 URI。
    let folder: IShellItem = unsafe { SHCreateItemFromParsingName(w!("shell:AppsFolder"), None) }
        .map_err(|_| "input: Windows could not access the installed applications folder")?;
    // 安全性：目录对象仍有效，BindToHandler 返回绑定于该目录的枚举器。
    let apps: IEnumShellItems = unsafe { folder.BindToHandler(None, &BHID_EnumItems) }
        .map_err(|_| "input: Windows could not enumerate installed applications")?;
    let mut found = None;
    let mut matching_ids = Vec::new();
    let mut matches = 0;
    loop {
        let mut next = [None];
        // 安全性：Next 只写入长度为 1 的缓冲区，枚举结束时没有对象。
        unsafe { apps.Next(&mut next, None) }.map_err(|_| "input: Windows application enumeration failed")?;
        let Some(item) = next[0].take() else {
            break;
        };
        let display = item_name(&item, SIGDN_NORMALDISPLAY).unwrap_or_default();
        let canonical = item_name(&item, SIGDN_PARENTRELATIVEPARSING).unwrap_or_default();
        if matches_app(name, &display, &canonical) {
            // 目录定义的唯一 ID 优先于本地化名称，例如系统同时注册两个「记事本」。
            if matches_id(name, &canonical) {
                found = Some(item);
                matches = 1;
                break;
            }
            matches += 1;
            if safe_id(&canonical) {
                matching_ids.push(canonical);
            }
            found = Some(item);
        }
    }
    if matches > 1 {
        return Err(format!(
            "open_ambiguous: more than one installed app matches; use its application ID from Start ({})",
            matching_ids.join(", ")
        ));
    }
    found.ok_or_else(|| "open_not_found: installed app not found; use the exact name shown in Start".into())
}

fn local_directory_path(name: &str) -> bool {
    let path = Path::new(name);
    path.is_absolute()
        && matches!(path.components().next(), Some(Component::Prefix(prefix)) if matches!(prefix.kind(), Prefix::Disk(_)))
        && !name.chars().any(char::is_control)
        && name.get(2..).is_some_and(|rest| !rest.contains(':'))
}

fn resolve_folder(name: &str) -> Result<IShellItem, String> {
    use std::os::windows::ffi::OsStrExt;

    let resolved = std::fs::canonicalize(name).map_err(|_| "open_not_found: local folder not found")?;
    if !matches!(resolved.components().next(), Some(Component::Prefix(prefix)) if matches!(prefix.kind(), Prefix::VerbatimDisk(_)))
        || !resolved.is_dir()
    {
        return Err("bad_command: open accepts only an existing local drive directory".into());
    }
    // Shell's parsing API accepts the normal drive-qualified spelling rather
    // than the verbatim prefix returned by canonicalize on Windows.
    let units: Vec<u16> = resolved.as_os_str().encode_wide().skip(4).chain(Some(0)).collect();
    // A local directory is already validated; no model-supplied command line or URI is parsed.
    let directory: IShellItem = unsafe { SHCreateItemFromParsingName(PCWSTR(units.as_ptr()), None) }
        .map_err(|_| "open_not_found: Windows could not resolve the local directory")?;
    Ok(directory)
}

pub(crate) fn launch(name: &str, before_launch: impl FnOnce() -> Result<(), String>) -> Result<&'static str, String> {
    let folder = local_directory_path(name.trim());
    let app = if folder {
        resolve_folder(name.trim())?
    } else {
        resolve(name)?
    };
    // 安全性：传给 ShellExecuteEx 的只有 Windows 目录对象提供的 PIDL，且没有命令行参数。
    unsafe {
        let pidl = SHGetIDListFromObject(&app).map_err(|_| "input: Windows could not resolve the application")?;
        let mut execute = SHELLEXECUTEINFOW {
            cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
            fMask: SEE_MASK_INVOKEIDLIST | SEE_MASK_FLAG_NO_UI | SEE_MASK_NOASYNC,
            lpVerb: if folder { w!("explore") } else { w!("open") },
            lpIDList: pidl.cast(),
            nShow: SW_SHOWNORMAL.0,
            ..Default::default()
        };
        let opened = before_launch().and_then(|()| {
            ShellExecuteExW(&mut execute).map_err(|_| "input: the Windows Shell rejected the application launch".into())
        });
        CoTaskMemFree(Some(pidl.cast()));
        opened?;
    }
    // 这里只确认系统接受打开请求，实际窗口由后续感知帧核验。
    Ok("windows-shell")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn installed_app_resolution_accepts_exact_names_and_package_ids() {
        assert!(matches_app("飞书", "飞书", "Feishu.Desktop"));
        assert!(matches_app("feishu.desktop", "飞书", "Feishu.Desktop"));
        assert!(!matches_app("飞", "飞书", "Feishu.Desktop"));
        assert!(!matches_app("飞书 --unsafe", "飞书", "Feishu.Desktop"));
        assert!(matches_app("示例：桌面", "示例：桌面", "Example.Desktop"));
        assert!(!matches_app("https://example.com/", "", "https://example.com/"));
        assert!(!matches_app(
            r"C:\Program Files\app.exe",
            "",
            r"C:\Program Files\app.exe"
        ));
    }

    #[test]
    fn registered_notepad_and_feishu_resolve_through_the_windows_shell() {
        // 仅对已安装两个应用的验收机启用。读取本机注册对象，不启动窗口或读取用户内容。
        if std::env::var("FREEFALL_WINDOWS_REGISTERED_APPS_E2E").as_deref() != Ok("1") {
            return;
        }
        crate::win::init().unwrap();
        for app_id in ["Microsoft.WindowsNotepad_8wekyb3d8bbwe!App", "com.electron.Feishu"] {
            let app = resolve(app_id).unwrap_or_else(|reason| panic!("{app_id}: {reason}"));
            assert_eq!(item_name(&app, SIGDN_PARENTRELATIVEPARSING).as_deref(), Some(app_id));
        }
    }

    #[test]
    fn builtin_aliases_match_registered_ids_across_languages() {
        assert!(matches_app(
            "File Explorer",
            "文件资源管理器",
            "Microsoft.Windows.Explorer"
        ));
        assert!(matches_app(
            "Calculator",
            "计算器",
            "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"
        ));
        assert!(matches_app(
            "Notepad",
            "记事本",
            "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"
        ));
        assert!(!matches_app("File Explorer", "其他", "Unrelated.App"));
        assert!(!matches_app(
            "File Explorer --unsafe",
            "文件资源管理器",
            "Microsoft.Windows.Explorer"
        ));
    }

    #[test]
    fn builtin_aliases_resolve_in_the_local_windows_application_catalogue() {
        if std::env::var("FREEFALL_WINDOWS_REGISTERED_APPS_E2E").as_deref() != Ok("1") {
            return;
        }
        crate::win::init().unwrap();
        for (alias, id) in [
            ("File Explorer", "Microsoft.Windows.Explorer"),
            ("Calculator", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
            ("Notepad", "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"),
        ] {
            let app = resolve(alias).unwrap_or_else(|reason| panic!("{alias}: {reason}"));
            assert_eq!(item_name(&app, SIGDN_PARENTRELATIVEPARSING).as_deref(), Some(id));
        }
    }

    #[test]
    fn local_directory_open_rejects_nonlocal_and_device_syntax() {
        assert!(local_directory_path(r"C:\test folder"));
        assert!(!local_directory_path(r"C:test"));
        assert!(!local_directory_path(r"\\server\share"));
        assert!(!local_directory_path(r"\\?\C:\test"));
        assert!(!local_directory_path(r"C:\file:stream"));
        assert!(!local_directory_path("https://example.com"));
    }

    #[test]
    fn local_directory_shell_resolution_rejects_files() {
        crate::win::init().unwrap();
        let root = Path::new(env!("CARGO_MANIFEST_DIR"));
        assert!(
            resolve_folder(root.to_str().unwrap()).is_ok(),
            "local directory should resolve"
        );
        assert!(resolve_folder(root.join("Cargo.toml").to_str().unwrap()).is_err());
    }
}
