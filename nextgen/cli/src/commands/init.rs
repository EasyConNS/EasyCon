//! `init` — scaffold an ECS script project (design §3.4, ported from .NET
//! `InitCommand.cs` / `ProjectScaffold.cs` on dev `1d742f2`).
//!
//! Layout matches the runtime discovery rules: `main.ecs` entry, `lib/*.ecs`
//! auto-imported (R3), `ImgLabel/` top-level `*.IL` labels, `models/` asset
//! convention. Python scaffolding (`initpy`) is out of scope (decision: no
//! Python in the Rust CLI). Conflict precheck writes nothing; `--force` only
//! overwrites the two template files, never deletes directories.

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::ExitCode;

use crate::cli::InitArgs;

const MAIN_FILE: &str = "main.ecs";
const MODULE_FILE: &str = "lib/mod1.ecs";
const LIB_DIR: &str = "lib";
const MODELS_DIR: &str = "models";
const LABELS_DIR: &str = "ImgLabel";

const MAIN_TEMPLATE: &str = "\
# main.ecs — 伊机控脚本项目入口
# 目录约定：
#   lib/*.ecs      自动导入，可直接调用其中的 FUNC（本例 ADD 在 lib/mod1.ecs）
#   ImgLabel/*.IL  识图标签（可留空）
#   models/        本地模型/字典资产（可留空；脚本按项目相对路径引用）
#
# 运行：在项目根目录执行
#   ezcon run main.ecs --port mock
# 编译：ezcon compile main.ecs
#
# 如需 Python 脚本与插件，请额外运行：ezcon initpy

$sum = ADD(1, 2)
PRINT \"欢迎使用伊机控\"
PRINT \"ADD(1, 2) = \" & $sum
";

const MODULE_TEMPLATE: &str = "\
# lib/mod1.ecs — 项目库模块（main 自动可见，无需 IMPORT）
FUNC ADD($a, $b):INT
    RETURN $a + $b
ENDFUNC
";

/// Mirrors `ScaffoldResult`: created/existing dirs, created files, conflicts and
/// an optional IO/path error. `success` iff no conflicts and no error.
#[derive(Default)]
struct ScaffoldResult {
    root: PathBuf,
    created_dirs: Vec<String>,
    existing_dirs: Vec<String>,
    created_files: Vec<String>,
    conflicts: Vec<String>,
    error: Option<String>,
}

impl ScaffoldResult {
    fn success(&self) -> bool {
        self.conflicts.is_empty() && self.error.is_none()
    }
}

pub fn run(args: InitArgs) -> ExitCode {
    let result = create(&args.path, args.force);

    if !result.success() {
        if let Some(error) = &result.error {
            eprintln!("错误: {error}");
            for dir in &result.created_dirs {
                eprintln!("  已创建目录  {dir}/");
            }
            for file in &result.created_files {
                eprintln!("  已写入文件  {file}");
            }
        } else {
            eprintln!("错误: 目标已存在以下文件，未做任何修改：");
            for conflict in &result.conflicts {
                eprintln!("  {conflict}");
            }
            eprintln!("使用 --force 覆盖，或换一个空目录。");
        }
        return ExitCode::from(1);
    }

    let root = result.root.display();
    println!("已初始化脚本项目: {root}");
    for dir in &result.created_dirs {
        println!("  创建目录  {dir}/");
    }
    for dir in &result.existing_dirs {
        println!("  已存在    {dir}/（保留）");
    }
    for file in &result.created_files {
        println!("  写入文件  {file}");
    }
    println!();
    println!("下一步:");
    println!("  cd {root}");
    println!("  ezcon run main.ecs --port mock");
    println!("  ezcon compile main.ecs");
    println!("  ezcon initpy            # 如需 Python 脚本与插件");
    ExitCode::SUCCESS
}

/// Port of `ProjectScaffold.Create`. Absolutizes the root, runs the occupancy
/// prechecks (zero writes on conflict), then creates dirs and writes templates.
fn create(root_path: &str, force: bool) -> ScaffoldResult {
    let root = absolutize(root_path);
    let mut result = ScaffoldResult {
        root: root.clone(),
        ..Default::default()
    };

    // Target is an existing file (e.g. `init a.txt`) → reject outright.
    if root.is_file() {
        result.error = Some(format!("目标路径是文件而非目录: {}", root.display()));
        return result;
    }

    let dirs = [LIB_DIR, MODELS_DIR, LABELS_DIR];
    let files = [MAIN_FILE, MODULE_FILE];

    // A directory slot occupied by a same-named file is a hard error (--force
    // never deletes files).
    for dir in dirs {
        let full = root.join(dir);
        if full.is_file() {
            result.error = Some(format!("目录位置被文件占据: {}", full.display()));
            return result;
        }
    }

    // A template slot occupied by a directory is always rejected; force only
    // permits overwriting files.
    for file in files {
        let full = root.join(file);
        if full.is_dir() {
            result.error = Some(format!("文件位置被目录占据: {}", full.display()));
            return result;
        }
        if !force && full.is_file() {
            result.conflicts.push(file.to_string());
        }
    }
    if !result.conflicts.is_empty() {
        return result;
    }

    if let Err(error) = write_scaffold(&root, &dirs, force, &mut result) {
        result.error = Some(error.to_string());
    }
    result
}

fn write_scaffold(
    root: &Path,
    dirs: &[&str],
    force: bool,
    result: &mut ScaffoldResult,
) -> std::io::Result<()> {
    fs::create_dir_all(root)?;
    for dir in dirs {
        let full = root.join(dir);
        if full.is_dir() {
            result.existing_dirs.push((*dir).to_string());
        } else {
            fs::create_dir_all(&full)?;
            result.created_dirs.push((*dir).to_string());
        }
    }
    write_template(&root.join(MAIN_FILE), MAIN_TEMPLATE, force)?;
    result.created_files.push(MAIN_FILE.to_string());
    write_template(&root.join(MODULE_FILE), MODULE_TEMPLATE, force)?;
    result.created_files.push(MODULE_FILE.to_string());
    Ok(())
}

/// UTF-8 no BOM + LF + trailing newline. `CreateNew` unless force, so a file
/// concurrently created after the precheck is not truncated.
fn write_template(path: &Path, content: &str, force: bool) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let mut options = fs::OpenOptions::new();
    options.write(true);
    if force {
        options.create(true).truncate(true);
    } else {
        options.create_new(true);
    }
    let mut file = options.open(path)?;
    let normalized = content.replace("\r\n", "\n");
    file.write_all(normalized.as_bytes())?;
    file.write_all(b"\n")?;
    Ok(())
}

/// `Path.GetFullPath` equivalent: absolutize against the cwd and lexically
/// normalize `.`/`..` without touching the filesystem (the root may not exist).
fn absolutize(path: &str) -> PathBuf {
    let joined = if Path::new(path).is_absolute() {
        PathBuf::from(path)
    } else {
        std::env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("."))
            .join(path)
    };
    let mut out = PathBuf::new();
    for component in joined.components() {
        use std::path::Component;
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                out.pop();
            }
            other => out.push(other.as_os_str()),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_root(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("ezcon-init-{tag}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        dir
    }

    #[test]
    fn scaffolds_ecs_layout() {
        let root = temp_root("fresh");
        let result = create(&root.to_string_lossy(), false);
        assert!(result.success(), "{:?}", result.error);
        assert!(root.join("main.ecs").is_file());
        assert!(root.join("lib/mod1.ecs").is_file());
        assert!(root.join("models").is_dir());
        assert!(root.join("ImgLabel").is_dir());
        assert_eq!(result.created_dirs, ["lib", "models", "ImgLabel"]);
        assert_eq!(result.created_files, ["main.ecs", "lib/mod1.ecs"]);
        let main = fs::read_to_string(root.join("main.ecs")).unwrap();
        assert!(main.contains("$sum = ADD(1, 2)"));
        assert!(main.ends_with('\n'));
        assert!(!main.contains('\r'));
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn conflict_writes_nothing_without_force() {
        let root = temp_root("conflict");
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("main.ecs"), "existing").unwrap();
        let result = create(&root.to_string_lossy(), false);
        assert!(!result.success());
        assert!(result.error.is_none());
        assert_eq!(result.conflicts, ["main.ecs"]);
        // No directories or module file created on conflict.
        assert!(!root.join("lib").exists());
        assert_eq!(
            fs::read_to_string(root.join("main.ecs")).unwrap(),
            "existing"
        );
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn force_overwrites_templates_keeps_dirs() {
        let root = temp_root("force");
        fs::create_dir_all(root.join("models")).unwrap();
        fs::write(root.join("main.ecs"), "old").unwrap();
        let result = create(&root.to_string_lossy(), true);
        assert!(result.success(), "{:?}", result.error);
        assert_eq!(result.existing_dirs, ["models"]);
        assert!(
            fs::read_to_string(root.join("main.ecs"))
                .unwrap()
                .contains("$sum = ADD(1, 2)")
        );
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn file_target_rejected() {
        let root = temp_root("filetarget");
        fs::create_dir_all(&root).unwrap();
        let file = root.join("a.txt");
        fs::write(&file, "x").unwrap();
        let result = create(&file.to_string_lossy(), false);
        assert!(!result.success());
        assert!(result.error.unwrap().contains("目标路径是文件而非目录"));
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn dir_slot_occupied_by_file_rejected() {
        let root = temp_root("diroccupied");
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("lib"), "x").unwrap();
        let result = create(&root.to_string_lossy(), true);
        assert!(!result.success());
        assert!(result.error.unwrap().contains("目录位置被文件占据"));
        let _ = fs::remove_dir_all(&root);
    }
}
