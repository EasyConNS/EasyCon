//! Module discovery and compile ordering for the PC project path (M3).
//!
//! Ports the visibility rules from `docs/ModuleImportRules.md` (R1–R5/R7):
//! main implicitly imports `<root>/lib/*.ecs` (R3, top level only), non-entry
//! directories are mutually visible (R1), the entry directory is exempt (R7),
//! and `IMPORT` resolves relative to the importing file (R2). Automatic edges
//! do not constrain compile order; explicit edges do. main is always last.
//!
//! The PC TreeWalk merges all modules into one environment (functions/structs
//! hoisted across the closure, top-level code run in compile order), so no
//! independent compilation / `.eci` interface extraction is needed here.

use std::collections::{HashMap, VecDeque};
use std::path::{Path, PathBuf};

use easycon_ecs::{StmtKind, Unit};

/// A parsed module in the project closure.
pub struct Module {
    /// Module name relative to the project root (POSIX, no `.ecs`).
    pub name: String,
    /// Canonical file path.
    pub path: PathBuf,
    /// Parsed compilation unit.
    pub unit: Unit,
    /// Explicit `IMPORT` dependencies, as module names.
    pub explicit_deps: Vec<String>,
}

fn module_name(root: &Path, path: &Path) -> String {
    let rel = path.strip_prefix(root).unwrap_or(path);
    let s = rel.to_string_lossy().replace('\\', "/");
    s.trim_end_matches(".ecs").to_owned()
}

fn is_ecs(path: &Path) -> bool {
    path.is_file()
        && path
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("ecs"))
}

fn scan_dir(dir: &Path, queue: &mut VecDeque<PathBuf>) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<PathBuf> = entries.flatten().map(|e| e.path()).collect();
    files.sort();
    for path in files {
        if is_ecs(&path) {
            queue.push_back(path);
        }
    }
}

/// Discovers the module closure of `main_path`, parses every module, and
/// returns them in compile order (explicit-edge level, then name; main last).
pub fn load_project(main_path: &Path) -> Result<Vec<Module>, String> {
    let main_path = main_path
        .canonicalize()
        .map_err(|e| format!("cannot read main script {}: {e}", main_path.display()))?;
    let root = main_path
        .parent()
        .ok_or("main script has no parent directory")?
        .to_path_buf();

    let mut by_key: HashMap<String, Module> = HashMap::new();
    let mut queue: VecDeque<PathBuf> = VecDeque::new();
    queue.push_back(main_path.clone());

    while let Some(path) = queue.pop_front() {
        let key = path.to_string_lossy().to_lowercase();
        if by_key.contains_key(&key) {
            continue;
        }
        let source = std::fs::read_to_string(&path)
            .map_err(|e| format!("cannot read module {}: {e}", path.display()))?;
        let name = module_name(&root, &path);
        let parsed = easycon_ecs::parse_named(&name, &source);
        if parsed.has_errors() {
            return Err(parsed.render_diagnostics());
        }
        let dir = path.parent().unwrap_or(&root).to_path_buf();

        // Explicit edges (R2): resolve relative to the importing file.
        let mut explicit_deps = Vec::new();
        for stmt in &parsed.unit.statements {
            if let StmtKind::Import { path: imp, .. } = &stmt.kind {
                let joined = dir.join(imp);
                if !joined.exists() {
                    return Err(format!("ECX0113 import target not found: {imp}"));
                }
                let target = joined
                    .canonicalize()
                    .map_err(|e| format!("cannot resolve import {imp}: {e}"))?;
                explicit_deps.push(module_name(&root, &target));
                queue.push_back(target);
            }
        }

        // R3: main implicitly imports top-level lib/*.ecs (not transitive).
        if path == main_path {
            scan_dir(&root.join("lib"), &mut queue);
        }
        // R1/R7: non-entry directories are mutually visible (direct children).
        if dir != root {
            scan_dir(&dir, &mut queue);
        }

        by_key.insert(
            key,
            Module {
                name,
                path,
                unit: parsed.unit,
                explicit_deps,
            },
        );
    }

    order_modules(by_key, &main_path, &root)
}

/// Computes explicit-edge levels (cycle → ECX0112) and sorts: level ascending,
/// then module name (case-insensitive); main is always last.
fn order_modules(
    by_key: HashMap<String, Module>,
    main_path: &Path,
    root: &Path,
) -> Result<Vec<Module>, String> {
    let main_name = module_name(root, main_path);
    let by_name: HashMap<String, &Module> = by_key.values().map(|m| (m.name.clone(), m)).collect();

    fn level_of(
        name: &str,
        by_name: &HashMap<String, &Module>,
        memo: &mut HashMap<String, usize>,
        visiting: &mut Vec<String>,
    ) -> Result<usize, String> {
        if let Some(&l) = memo.get(name) {
            return Ok(l);
        }
        if visiting.iter().any(|v| v == name) {
            return Err(format!("ECX0112 import cycle at module '{name}'"));
        }
        let Some(m) = by_name.get(name) else {
            return Ok(0);
        };
        visiting.push(name.to_owned());
        let mut level = 0;
        for dep in &m.explicit_deps {
            let dl = level_of(dep, by_name, memo, visiting)?;
            level = level.max(dl + 1);
        }
        visiting.pop();
        memo.insert(name.to_owned(), level);
        Ok(level)
    }

    let mut memo = HashMap::new();
    let mut visiting = Vec::new();
    let mut ordered: Vec<&Module> = Vec::new();
    for m in by_key.values() {
        if m.name == main_name {
            continue;
        }
        level_of(&m.name, &by_name, &mut memo, &mut visiting)?;
        ordered.push(m);
    }
    ordered.sort_by(|a, b| {
        let la = memo.get(&a.name).copied().unwrap_or(0);
        let lb = memo.get(&b.name).copied().unwrap_or(0);
        la.cmp(&lb)
            .then_with(|| a.name.to_lowercase().cmp(&b.name.to_lowercase()))
    });

    let mut result: Vec<Module> = Vec::new();
    for m in ordered {
        // Re-own the module out of the map by path key.
        let key = m.path.to_string_lossy().to_lowercase();
        if let Some(owned) = by_key.get(&key) {
            result.push(Module {
                name: owned.name.clone(),
                path: owned.path.clone(),
                unit: owned.unit.clone(),
                explicit_deps: owned.explicit_deps.clone(),
            });
        }
    }
    if let Some(main) = by_key.get(&main_path.to_string_lossy().to_lowercase()) {
        result.push(Module {
            name: main.name.clone(),
            path: main.path.clone(),
            unit: main.unit.clone(),
            explicit_deps: main.explicit_deps.clone(),
        });
    }
    Ok(result)
}
