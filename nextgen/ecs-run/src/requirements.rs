//! Static hardware-requirement analysis of a parsed ECS unit.
//!
//! Mirrors the .NET `ScriptHardwareRequirements` pass: before connecting any
//! device the host learns whether the script drives the pad (`KeyAction`),
//! needs a live capture source (`RequiresLiveCapture`) and which image labels
//! it references (`ReferencedLabels`). The CLI uses this to connect only what
//! the script actually needs, in the .NET order (pad first, then capture).
//!
//! This is a conservative whole-unit scan (every function body, not just the
//! call-graph reachable from the entry): over-connecting a capability is
//! harmless, under-connecting would break vision. Reachability pruning can be
//! added later without changing the contract.

use std::collections::BTreeSet;

use easycon_ecs::{Callee, Expr, ExprKind, ForSpec, Stmt, StmtKind, Unit};

/// Hardware capabilities a script needs, discovered without executing it.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct Requirements {
    /// Any `KeyPress`/`KeyAction`/`StickPress`/`StickAction` statement.
    pub key_action: bool,
    /// Any `@label`, `FRAME(...)` or `OCR(...)` use.
    pub requires_capture: bool,
    /// Referenced `@label` names, distinct and Ordinal-sorted.
    pub labels: Vec<String>,
}

/// Analyzes one parsed unit for its hardware requirements.
pub fn analyze(unit: &Unit) -> Requirements {
    let mut walker = Walker::default();
    walker.stmts(&unit.statements);
    Requirements {
        key_action: walker.key_action,
        requires_capture: walker.requires_capture,
        labels: walker.labels.into_iter().collect(),
    }
}

#[derive(Default)]
struct Walker {
    key_action: bool,
    requires_capture: bool,
    labels: BTreeSet<String>,
}

impl Walker {
    fn stmts(&mut self, stmts: &[Stmt]) {
        for stmt in stmts {
            self.stmt(&stmt.kind);
        }
    }

    fn stmt(&mut self, kind: &StmtKind) {
        match kind {
            StmtKind::KeyPress { duration, .. } => {
                self.key_action = true;
                if let Some(duration) = duration {
                    self.expr(duration);
                }
            }
            StmtKind::KeyAction { .. } | StmtKind::StickAction { .. } => {
                self.key_action = true;
            }
            StmtKind::StickPress { duration, .. } => {
                self.key_action = true;
                if let Some(duration) = duration {
                    self.expr(duration);
                }
            }
            StmtKind::Wait(expr) | StmtKind::Return(Some(expr)) => self.expr(expr),
            StmtKind::Assign { target, value, .. } => {
                self.expr(target);
                self.expr(value);
            }
            StmtKind::Call { name, args, .. } => {
                self.capture_call(name);
                for arg in args {
                    self.expr(arg);
                }
            }
            StmtKind::If {
                branches,
                else_body,
            } => {
                for branch in branches {
                    self.expr(&branch.condition);
                    self.stmts(&branch.body);
                }
                if let Some(body) = else_body {
                    self.stmts(body);
                }
            }
            StmtKind::While { condition, body } | StmtKind::Until { condition, body } => {
                self.expr(condition);
                self.stmts(body);
            }
            StmtKind::For { spec, body } => {
                match spec {
                    ForSpec::Count(expr) => self.expr(expr),
                    ForSpec::Range { from, to, .. } => {
                        self.expr(from);
                        self.expr(to);
                    }
                    ForSpec::Infinite => {}
                }
                self.stmts(body);
            }
            StmtKind::Func { body, .. } => self.stmts(body),
            StmtKind::ConstDecl { value, .. } => self.expr(value),
            StmtKind::Return(None)
            | StmtKind::Break { .. }
            | StmtKind::Continue
            | StmtKind::StructDecl { .. }
            | StmtKind::StructField(_)
            | StmtKind::ExternFunc { .. }
            | StmtKind::Import { .. }
            | StmtKind::Empty => {}
        }
    }

    fn expr(&mut self, expr: &Expr) {
        match &expr.kind {
            ExprKind::ImageLabel { name } => {
                self.requires_capture = true;
                self.labels.insert(name.clone());
            }
            ExprKind::Unary { operand, .. } => self.expr(operand),
            ExprKind::Binary { left, right, .. } => {
                self.expr(left);
                self.expr(right);
            }
            ExprKind::Parenthesized(inner) => self.expr(inner),
            ExprKind::ArrayLiteral { elements, .. } => {
                for element in elements {
                    self.expr(element);
                }
            }
            ExprKind::Index { base, index } => {
                self.expr(base);
                self.expr(index);
            }
            ExprKind::Slice { base, start, end } => {
                self.expr(base);
                if let Some(start) = start {
                    self.expr(start);
                }
                if let Some(end) = end {
                    self.expr(end);
                }
            }
            ExprKind::Call { callee, args } => {
                match callee {
                    Callee::Name { name, .. } => self.capture_call(name),
                    Callee::Expr(inner) => self.expr(inner),
                }
                for arg in args {
                    self.expr(arg);
                }
            }
            ExprKind::Field { base, .. } => self.expr(base),
            ExprKind::Literal(_)
            | ExprKind::Variable { .. }
            | ExprKind::Constant { .. }
            | ExprKind::RuntimeValue { .. }
            | ExprKind::StructInit { .. }
            | ExprKind::Discard
            | ExprKind::Error => {}
        }
    }

    /// `FRAME`/`OCR` pull a live frame; `ROI`/`CROP`/`OCR_INIT`/`OCR_CONF` do not.
    fn capture_call(&mut self, name: &str) {
        if name == "FRAME" || name == "OCR" {
            self.requires_capture = true;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn analyze_source(source: &str) -> Requirements {
        let parsed = easycon_ecs::parse(source);
        assert!(!parsed.has_errors(), "{}", parsed.render_diagnostics());
        analyze(&parsed.unit)
    }

    #[test]
    fn empty_script_needs_nothing() {
        let reqs = analyze_source("PRINT \"hi\"\nWAIT 100\n");
        assert_eq!(reqs, Requirements::default());
    }

    #[test]
    fn key_statements_set_key_action() {
        let reqs = analyze_source("A\nB DOWN\nLS UP\nRS RESET\n");
        assert!(reqs.key_action);
        assert!(!reqs.requires_capture);
        assert!(reqs.labels.is_empty());
    }

    #[test]
    fn labels_and_frame_and_ocr_need_capture() {
        let reqs = analyze_source("$x = @foo\n$y = FRAME()\n$z = OCR(0,0,10,10,\"eng\")\n");
        assert!(reqs.requires_capture);
        assert!(!reqs.key_action);
        assert_eq!(reqs.labels, vec!["foo".to_string()]);
    }

    #[test]
    fn labels_are_distinct_and_ordinal_sorted() {
        let reqs = analyze_source("$a = @zeta\n$b = @alpha\n$c = @zeta\n$d = @Alpha\n");
        assert_eq!(
            reqs.labels,
            vec!["Alpha".to_string(), "alpha".to_string(), "zeta".to_string()]
        );
    }

    #[test]
    fn nested_control_flow_and_functions_are_scanned() {
        let reqs = analyze_source(
            "FUNC helper()\nA 50\n$x = @inner\nENDFUNC\nIF 1\nWHILE 1\n$y = @loop\nEND\nELSE\nB\nEND\nFOR $i = 0 TO 3\n$z = FRAME()\nNEXT\n",
        );
        assert!(reqs.key_action);
        assert!(reqs.requires_capture);
        assert_eq!(reqs.labels, vec!["inner".to_string(), "loop".to_string()]);
    }

    #[test]
    fn roi_and_ocr_conf_do_not_need_capture() {
        let reqs = analyze_source("$img = \"x\"\n$r = ROI($img,0,0,1,1)\n$c = OCR_CONF()\n");
        assert!(!reqs.requires_capture);
    }
}
