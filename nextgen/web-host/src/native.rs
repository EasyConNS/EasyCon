//! Portable native-asset resolution for the green (self-contained) package.
//!
//! The program ships its native vision/OCR runtime beside the executable so it runs
//! without any system-level install (no Homebrew / system OpenCV / Tesseract):
//!
//! ```text
//! <exe_dir>/native/<rid>/
//!   libeasycon_opencv.dylib | easycon_opencv.dll | libeasycon_opencv.so   (ABI bridge)
//!   libopencv_* / opencv_*                                                (OpenCV >= 5)
//!   libtesseract.dylib | tesseract5.dll | libtesseract.so                 (Tesseract 5)
//!   tessdata/eng.traineddata ...                                          (trusted models)
//! ```
//!
//! `<rid>` matches `easycon_sense::vision` (`osx-arm64`, `win-x64`, `linux-x64`, …).
//! OpenCV already resolves this directory (`EASYCON_OPENCV_DIR` override, then beside
//! the exe); Tesseract resolves the same directory here. Explicit env overrides win.

use std::{
    ffi::OsString,
    path::{Path, PathBuf},
};

/// Platform runtime identifier, matching the OpenCV bridge asset layout.
pub fn rid() -> Result<&'static str, String> {
    match (std::env::consts::OS, std::env::consts::ARCH) {
        ("windows", "x86_64") => Ok("win-x64"),
        ("windows", "aarch64") => Ok("win-arm64"),
        ("macos", "aarch64") => Ok("osx-arm64"),
        ("macos", "x86_64") => Ok("osx-x64"),
        ("linux", "x86_64") => Ok("linux-x64"),
        ("linux", "aarch64") => Ok("linux-arm64"),
        _ => Err("unsupported platform or architecture".into()),
    }
}

/// Tesseract 5 shared-library filename for the green package on this platform.
pub fn tesseract_filename() -> &'static str {
    if cfg!(target_os = "windows") {
        "tesseract5.dll"
    } else if cfg!(target_os = "macos") {
        "libtesseract.dylib"
    } else {
        "libtesseract.so"
    }
}

/// The deployed native directory: `EASYCON_NATIVE_DIR` override, else `native/<rid>`
/// beside the executable. `None` when no green package is present.
pub fn deployed_dir() -> Option<PathBuf> {
    if let Some(dir) = std::env::var_os("EASYCON_NATIVE_DIR") {
        if !dir.is_empty() {
            return Some(PathBuf::from(dir));
        }
    }
    let exe = std::env::current_exe().ok()?;
    let dir = exe.parent()?.join("native").join(rid().ok()?);
    dir.is_dir().then_some(dir)
}

/// Resolve the Tesseract library + tessdata directory for the green package.
/// Explicit `EASYCON_TESSERACT_LIBRARY` / `EASYCON_TESSDATA` win; otherwise the
/// deployed `native/<rid>/` directory.
pub fn tesseract_paths() -> Result<(PathBuf, PathBuf), String> {
    resolve_tesseract(
        std::env::var_os("EASYCON_TESSERACT_LIBRARY"),
        std::env::var_os("EASYCON_TESSDATA"),
        deployed_dir().as_deref(),
    )
}

fn resolve_tesseract(
    lib: Option<OsString>,
    data: Option<OsString>,
    deployed: Option<&Path>,
) -> Result<(PathBuf, PathBuf), String> {
    if let (Some(lib), Some(data)) = (lib, data) {
        return Ok((PathBuf::from(lib), PathBuf::from(data)));
    }
    if let Some(dir) = deployed {
        let lib = dir.join(tesseract_filename());
        let data = dir.join("tessdata");
        if lib.is_file() && data.is_dir() {
            return Ok((lib, data));
        }
    }
    Err("未配置 OCR 原生运行时：设置 EASYCON_TESSERACT_LIBRARY/EASYCON_TESSDATA，或随程序分发 native/<rid>/（含 tesseract 库与 tessdata）".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rid_matches_current_platform() {
        assert!(rid().is_ok());
    }

    #[test]
    fn env_override_wins_over_deployed() {
        let (lib, data) = resolve_tesseract(
            Some("/x/libtesseract".into()),
            Some("/x/tessdata".into()),
            Some(Path::new("/ignored")),
        )
        .unwrap();
        assert_eq!(lib, PathBuf::from("/x/libtesseract"));
        assert_eq!(data, PathBuf::from("/x/tessdata"));
    }

    #[test]
    fn deployed_green_directory_is_used() {
        let dir = std::env::temp_dir().join(format!("easycon-native-test-{}", std::process::id()));
        std::fs::create_dir_all(dir.join("tessdata")).unwrap();
        std::fs::write(dir.join(tesseract_filename()), b"stub").unwrap();
        let (lib, data) = resolve_tesseract(None, None, Some(&dir)).unwrap();
        assert_eq!(lib, dir.join(tesseract_filename()));
        assert_eq!(data, dir.join("tessdata"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn missing_runtime_is_reported() {
        assert!(resolve_tesseract(None, None, None).is_err());
        let dir = std::env::temp_dir().join(format!("easycon-native-empty-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        assert!(resolve_tesseract(None, None, Some(&dir)).is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
