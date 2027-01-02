//! `labels` — legacy IL label resource tooling (design §3.5, decision D + labels).
//!
//! The .NET `labels convert` (`LabelsCommand.cs`) is entirely MAA-specific: it
//! converts an `ImgLabel` directory into a standalone *Maa resource* via
//! `MaaLabelConverter.Build` and an explicit `MaaOcrProfile`. Decision D removes
//! MAA, so that conversion semantics no longer exists. Per the user's labels
//! decision the **command name and arguments are kept** (`labels convert
//! <directory> [--output] [--recursive]`) but the internals become a **native
//! inventory + validation**: scan the directory for `.il` templates, validate
//! each loads as a native image + match config, and report. No Maa resource is
//! produced. `--compatibility` / `--ocr-profile` are dropped (decision D3).
//!
//! Output JSON keeps the .NET shape `{Published, generation, directory, Report}`
//! (`LabelsCommand.cs:35-41`); exit 0 iff `Published && ErrorCount == 0`, else 1.
//! Banner is suppressed for `labels` (`framework::banner_suppressed`).

use std::path::PathBuf;
use std::process::ExitCode;

use easycon_sense::ecs_vision::LabelCatalog;
use easycon_sense::project::load_label_template_at;
use serde_json::json;
use sha2::{Digest, Sha256};

use crate::cli::{ConvertArgs, LabelsArgs, LabelsCommand};

pub fn run(args: LabelsArgs) -> ExitCode {
    match args.command {
        LabelsCommand::Convert(args) => convert(args),
    }
}

fn convert(args: ConvertArgs) -> ExitCode {
    // .NET: Path.GetFullPath(directory); DirectoryNotFoundException(source) on miss.
    let source = match std::path::absolute(&args.directory) {
        Ok(path) => path,
        Err(error) => {
            eprintln!("标签转换失败: {error}");
            return ExitCode::from(1);
        }
    };
    if !source.is_dir() {
        // DirectoryNotFoundException.Message is the path itself.
        eprintln!("标签转换失败: {}", source.display());
        return ExitCode::from(1);
    }

    let catalog = if args.recursive {
        LabelCatalog::scan_recursive(&[source.clone()])
    } else {
        LabelCatalog::scan(&[source.clone()])
    };

    // Validate every selected template as a native image + match config.
    let mut errors = Vec::new();
    let mut valid = 0usize;
    for (name, path) in catalog.entries() {
        match load_label_template_at(path) {
            Ok(_) => valid += 1,
            Err(error) => errors.push(json!({
                "Name": name,
                "File": path.display().to_string(),
                "Message": error.to_string(),
            })),
        }
    }
    let shadows: Vec<_> = catalog
        .shadows
        .iter()
        .map(|(name, path)| json!({ "Name": name, "File": path.display().to_string() }))
        .collect();

    let error_count = errors.len();
    let selected = catalog.selected_count();
    let published = error_count == 0 && selected > 0;

    // Stable content id of the validated catalog (native analog of the Maa
    // generation id): SHA-256 over the sorted name/file/validity triples.
    let generation = catalog_generation(&catalog, &errors);

    // --output: write a native catalog manifest (no Maa resource). The derived
    // directory is reported back like the .NET generation directory.
    let directory = match &args.output {
        Some(out) => match write_manifest(out, &catalog, &errors) {
            Ok(dir) => Some(dir),
            Err(error) => {
                eprintln!("标签转换失败: {error}");
                return ExitCode::from(1);
            }
        },
        None => None,
    };

    let report = json!({
        "ErrorCount": error_count,
        "TotalFiles": catalog.total_files,
        "Selected": selected,
        "Valid": valid,
        "Errors": errors,
        "Shadows": shadows,
    });
    let output = json!({
        "Published": published,
        "generation": generation,
        "directory": directory,
        "Report": report,
    });
    println!(
        "{}",
        serde_json::to_string_pretty(&output).expect("serialize labels report")
    );

    if published && error_count == 0 {
        ExitCode::SUCCESS
    } else {
        ExitCode::from(1)
    }
}

/// SHA-256 (hex, first 16 chars) over sorted `name\tfile\tok` lines — a stable
/// native generation id for the validated catalog.
fn catalog_generation(catalog: &LabelCatalog, errors: &[serde_json::Value]) -> String {
    let failed: std::collections::BTreeSet<String> = errors
        .iter()
        .filter_map(|e| e.get("Name").and_then(|n| n.as_str()).map(str::to_owned))
        .collect();
    let mut hasher = Sha256::new();
    for (name, path) in catalog.entries() {
        let ok = !failed.contains(name);
        hasher.update(format!("{name}\t{}\t{ok}\n", path.display()).as_bytes());
    }
    let digest = hasher.finalize();
    let hex: String = digest.iter().map(|b| format!("{b:02x}")).collect();
    hex[..16].to_owned()
}

/// Write `catalog.json` (native inventory manifest) into `out`, creating the
/// directory. Returns the canonical output directory path.
fn write_manifest(
    out: &str,
    catalog: &LabelCatalog,
    errors: &[serde_json::Value],
) -> Result<String, String> {
    let dir = PathBuf::from(out);
    std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
    let failed: std::collections::BTreeSet<String> = errors
        .iter()
        .filter_map(|e| e.get("Name").and_then(|n| n.as_str()).map(str::to_owned))
        .collect();
    let labels: Vec<_> = catalog
        .entries()
        .iter()
        .map(|(name, path)| {
            json!({
                "Name": name,
                "File": path.display().to_string(),
                "Valid": !failed.contains(name),
            })
        })
        .collect();
    let manifest = json!({
        "TotalFiles": catalog.total_files,
        "Selected": catalog.selected_count(),
        "Labels": labels,
        "Shadows": catalog
            .shadows
            .iter()
            .map(|(n, p)| json!({ "Name": n, "File": p.display().to_string() }))
            .collect::<Vec<_>>(),
    });
    let file = dir.join("catalog.json");
    std::fs::write(
        &file,
        serde_json::to_string_pretty(&manifest).map_err(|e| e.to_string())?,
    )
    .map_err(|e| e.to_string())?;
    let canonical = std::fs::canonicalize(&dir).unwrap_or(dir);
    Ok(canonical.display().to_string())
}
