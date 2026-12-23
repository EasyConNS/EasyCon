//! Line-oriented recursive-descent parser.
//!
//! The .NET implementation parses one line at a time and assembles blocks with
//! an explicit stack of statement lists. The same structure is kept here so
//! recovery behaviour and diagnostics stay close to the original.

use crate::ast::*;
use crate::diagnostic::codes;
use crate::options::SyntaxOptions;
use crate::token::TokenKind;
use crate::{Diagnostic, SourceText, Span, Stmt, StmtKind, Token};

pub(crate) fn parse(
    tokens: &[Token],
    options: &SyntaxOptions,
    source: &SourceText,
) -> (Unit, Vec<Diagnostic>) {
    let mut parser = Parser {
        tokens,
        options: *options,
        source,
        start: 0,
        end: 0,
        pos: 0,
        diagnostics: Vec::new(),
    };
    let unit = Unit {
        statements: parser.parse_program(),
    };
    (unit, parser.diagnostics)
}

struct Parser<'a> {
    tokens: &'a [Token],
    options: SyntaxOptions,
    source: &'a SourceText,
    /// First token index of the current line.
    start: usize,
    /// One past the last token index of the current line.
    end: usize,
    /// Cursor within the current line.
    pos: usize,
    diagnostics: Vec<Diagnostic>,
}

/// Result of parsing one line.
enum Parsed {
    Stmt(Stmt),
    IfStart {
        condition: Expr,
        span: Span,
    },
    Elif {
        condition: Expr,
        span: Span,
    },
    Else {
        span: Span,
    },
    WhileStart {
        condition: Expr,
        span: Span,
    },
    UntilStart {
        condition: Expr,
        span: Span,
    },
    ForStart {
        spec: ForSpec,
        span: Span,
    },
    FuncStart {
        name: String,
        params: Vec<Param>,
        returns: Option<TypeClause>,
        span: Span,
    },
    StructStart {
        name: String,
        span: Span,
    },
    End {
        kind: EndKind,
        span: Span,
    },
}

impl Parsed {
    fn span(&self) -> Span {
        match self {
            Self::Stmt(stmt) => stmt.span,
            Self::IfStart { span, .. }
            | Self::Elif { span, .. }
            | Self::Else { span }
            | Self::WhileStart { span, .. }
            | Self::UntilStart { span, .. }
            | Self::ForStart { span, .. }
            | Self::FuncStart { span, .. }
            | Self::StructStart { span, .. }
            | Self::End { span, .. } => *span,
        }
    }
}

#[derive(Clone, Copy)]
enum EndKind {
    Any,
    If,
    For,
    Func,
}

struct Frame {
    header: Block,
    body: Vec<FrameItem>,
    saw_else: bool,
    comment: Option<String>,
}

enum Block {
    If {
        condition: Expr,
        span: Span,
    },
    While {
        condition: Expr,
        span: Span,
    },
    Until {
        condition: Expr,
        span: Span,
    },
    For {
        spec: ForSpec,
        span: Span,
    },
    Func {
        name: String,
        params: Vec<Param>,
        returns: Option<TypeClause>,
        span: Span,
    },
    Struct {
        name: String,
        span: Span,
    },
}

impl Block {
    fn span(&self) -> Span {
        match self {
            Self::If { span, .. }
            | Self::While { span, .. }
            | Self::Until { span, .. }
            | Self::For { span, .. }
            | Self::Func { span, .. }
            | Self::Struct { span, .. } => *span,
        }
    }
}

enum FrameItem {
    Stmt(Stmt),
    Elif { condition: Expr, span: Span },
    Else,
}

impl Parser<'_> {
    fn parse_program(&mut self) -> Vec<Stmt> {
        let mut root = Vec::new();
        let mut frames: Vec<Frame> = Vec::new();

        for (start, end) in self.line_ranges() {
            self.start = start;
            self.end = end;
            self.pos = 0;

            if start == end {
                let span = self.line_span(start, end);
                push_stmt(&mut root, &mut frames, Stmt::empty(span));
                continue;
            }

            let mut line_end = end;
            let mut comment = None;
            if self.tokens[end - 1].kind == TokenKind::Comment {
                if end - start == 1 {
                    let token = &self.tokens[start];
                    let mut stmt = Stmt::empty(token.span);
                    stmt.comment = Some(token.text.clone());
                    push_stmt(&mut root, &mut frames, stmt);
                    continue;
                }
                line_end = end - 1;
                comment = Some(self.tokens[end - 1].text.clone());
            }
            self.end = line_end;

            let parsed = self.parse_statement();
            let span = parsed.span();

            match parsed {
                Parsed::Stmt(mut stmt) => {
                    stmt.comment = comment;
                    if matches!(stmt.kind, StmtKind::Import { .. }) {
                        // Every open block list starts with its header, so an
                        // IMPORT inside any block always has a prior statement.
                        let has_prior = !frames.is_empty()
                            || root.iter().any(|existing| {
                                !matches!(existing.kind, StmtKind::Import { .. } | StmtKind::Empty)
                            });
                        if has_prior {
                            self.report(
                                codes::BAD_STRUCTURE,
                                span,
                                "IMPORT statements must appear before other statements",
                            );
                        }
                    }
                    if matches!(stmt.kind, StmtKind::ExternFunc { .. }) && !frames.is_empty() {
                        self.report(
                            codes::BAD_STRUCTURE,
                            span,
                            "EXTERN declarations must be at top level",
                        );
                        stmt = Stmt::empty(span);
                    }
                    push_stmt(&mut root, &mut frames, stmt);
                }
                Parsed::IfStart { condition, span } => frames.push(Frame {
                    header: Block::If { condition, span },
                    body: Vec::new(),
                    saw_else: false,
                    comment,
                }),
                Parsed::WhileStart { condition, span } => frames.push(Frame {
                    header: Block::While { condition, span },
                    body: Vec::new(),
                    saw_else: false,
                    comment,
                }),
                Parsed::UntilStart { condition, span } => frames.push(Frame {
                    header: Block::Until { condition, span },
                    body: Vec::new(),
                    saw_else: false,
                    comment,
                }),
                Parsed::ForStart { spec, span } => frames.push(Frame {
                    header: Block::For { spec, span },
                    body: Vec::new(),
                    saw_else: false,
                    comment,
                }),
                Parsed::FuncStart {
                    name,
                    params,
                    returns,
                    span,
                } => {
                    if frames.is_empty() {
                        frames.push(Frame {
                            header: Block::Func {
                                name,
                                params,
                                returns,
                                span,
                            },
                            body: Vec::new(),
                            saw_else: false,
                            comment,
                        });
                    } else {
                        self.report(
                            codes::BAD_STRUCTURE,
                            span,
                            "functions must be defined at top level",
                        );
                        push_stmt(&mut root, &mut frames, Stmt::empty(span));
                    }
                }
                Parsed::StructStart { name, span } => {
                    if frames.is_empty() {
                        frames.push(Frame {
                            header: Block::Struct { name, span },
                            body: Vec::new(),
                            saw_else: false,
                            comment,
                        });
                    } else {
                        self.report(
                            codes::BAD_STRUCTURE,
                            span,
                            "STRUCT must be defined at top level",
                        );
                        push_stmt(&mut root, &mut frames, Stmt::empty(span));
                    }
                }
                Parsed::Elif { condition, span } => {
                    let Some(frame) = frames.last_mut() else {
                        self.report(codes::BAD_STRUCTURE, span, "ELIF has no matching IF");
                        continue;
                    };
                    if !matches!(frame.header, Block::If { .. }) {
                        self.report(codes::BAD_STRUCTURE, span, "ELIF has no matching IF");
                        frame.body.push(FrameItem::Stmt(Stmt::empty(span)));
                    } else if frame.saw_else {
                        self.report(codes::BAD_STRUCTURE, span, "ELIF cannot follow ELSE");
                        frame.body.push(FrameItem::Stmt(Stmt::empty(span)));
                    } else {
                        frame.body.push(FrameItem::Elif { condition, span });
                    }
                }
                Parsed::Else { .. } => {
                    let Some(frame) = frames.last_mut() else {
                        self.report(codes::BAD_STRUCTURE, span, "ELSE has no matching IF");
                        continue;
                    };
                    if !matches!(frame.header, Block::If { .. }) {
                        self.report(codes::BAD_STRUCTURE, span, "ELSE has no matching IF");
                        frame.body.push(FrameItem::Stmt(Stmt::empty(span)));
                    } else if frame.saw_else {
                        self.report(
                            codes::BAD_STRUCTURE,
                            span,
                            "only one ELSE is allowed per IF",
                        );
                        frame.body.push(FrameItem::Stmt(Stmt::empty(span)));
                    } else {
                        frame.saw_else = true;
                        frame.body.push(FrameItem::Else);
                    }
                }
                Parsed::End { kind, span } => {
                    let Some(frame) = frames.last() else {
                        self.report(codes::BAD_STRUCTURE, span, "unexpected end of block");
                        push_stmt(&mut root, &mut frames, Stmt::empty(span));
                        continue;
                    };
                    let expected = match kind {
                        EndKind::Any => "END",
                        EndKind::If => "ENDIF",
                        EndKind::For => "NEXT",
                        EndKind::Func => "ENDFUNC",
                    };
                    let matches = match kind {
                        EndKind::Any => true,
                        EndKind::If => matches!(frame.header, Block::If { .. }),
                        EndKind::For => matches!(frame.header, Block::For { .. }),
                        EndKind::Func => matches!(frame.header, Block::Func { .. }),
                    };
                    if !matches {
                        self.report(
                            codes::BAD_STRUCTURE,
                            span,
                            format!("{expected} does not close the current block"),
                        );
                        push_stmt(&mut root, &mut frames, Stmt::empty(span));
                        continue;
                    }
                    let frame = frames.pop().expect("checked above");
                    let closing = close_frame(frame);
                    push_stmt(&mut root, &mut frames, closing);
                }
            }
        }

        if let Some(frame) = frames.last() {
            self.report(
                codes::BAD_STRUCTURE,
                frame.header.span(),
                "block is not closed",
            );
        }
        root
    }

    fn line_ranges(&self) -> Vec<(usize, usize)> {
        let mut ranges = Vec::new();
        let mut start = 0;
        let mut index = 0;
        while index < self.tokens.len() {
            match self.tokens[index].kind {
                TokenKind::Newline => {
                    ranges.push((start, index));
                    start = index + 1;
                }
                TokenKind::Eof => break,
                _ => {}
            }
            index += 1;
        }
        if start < index {
            ranges.push((start, index));
        }
        ranges
    }

    fn parse_statement(&mut self) -> Parsed {
        let Some(first) = self.current().cloned() else {
            return Parsed::Stmt(Stmt::empty(self.line_span(self.start, self.end)));
        };

        match first.kind {
            TokenKind::Const => Parsed::Stmt(self.parse_const_or_discard()),
            TokenKind::Var => Parsed::Stmt(self.parse_assignment_or_decl()),
            TokenKind::Import => Parsed::Stmt(self.parse_import()),
            TokenKind::Struct => {
                let token = self.advance().expect("current token");
                let name = self.match_kind(TokenKind::Ident, "struct name");
                self.match_eof();
                Parsed::StructStart {
                    name: name.map(|token| token.text).unwrap_or_default(),
                    span: token.span,
                }
            }
            TokenKind::If | TokenKind::Elif => {
                let keyword = self.advance().expect("current token");
                let condition = self.parse_expression(0);
                self.match_eof();
                if keyword.kind == TokenKind::If {
                    Parsed::IfStart {
                        condition,
                        span: keyword.span,
                    }
                } else {
                    Parsed::Elif {
                        condition,
                        span: keyword.span,
                    }
                }
            }
            TokenKind::Else if self.line_len() == 1 => Parsed::Else { span: first.span },
            TokenKind::EndIf if self.line_len() == 1 => Parsed::End {
                kind: EndKind::If,
                span: first.span,
            },
            TokenKind::While => {
                let token = self.advance().expect("current token");
                let condition = self.parse_expression(0);
                self.match_eof();
                Parsed::WhileStart {
                    condition,
                    span: token.span,
                }
            }
            TokenKind::Until => {
                let token = self.advance().expect("current token");
                let condition = self.parse_expression(0);
                self.match_eof();
                Parsed::UntilStart {
                    condition,
                    span: token.span,
                }
            }
            TokenKind::For => {
                let (spec, span) = self.parse_for();
                Parsed::ForStart { spec, span }
            }
            TokenKind::Break | TokenKind::Continue => Parsed::Stmt(self.parse_loop_control()),
            TokenKind::Next if self.line_len() == 1 => Parsed::End {
                kind: EndKind::For,
                span: first.span,
            },
            TokenKind::Extern => Parsed::Stmt(self.parse_extern_func()),
            TokenKind::Func => {
                let (name, params, returns, span) = self.parse_func_decl();
                Parsed::FuncStart {
                    name,
                    params,
                    returns,
                    span,
                }
            }
            TokenKind::EndFunc if self.line_len() == 1 => Parsed::End {
                kind: EndKind::Func,
                span: first.span,
            },
            TokenKind::Return => Parsed::Stmt(self.parse_return()),
            TokenKind::End if self.line_len() == 1 => Parsed::End {
                kind: EndKind::Any,
                span: first.span,
            },
            TokenKind::Int if self.line_len() == 1 => {
                if !self.options.legacy.implicit_wait {
                    self.report(
                        codes::LEGACY_SYNTAX_DISABLED,
                        first.span,
                        "a bare integer line is an implicit WAIT; enable legacy `implicit_wait`",
                    );
                }
                Parsed::Stmt(self.parse_bare_wait())
            }
            TokenKind::Button | TokenKind::Stick | TokenKind::Direction => {
                Parsed::Stmt(self.parse_key_statement())
            }
            _ => Parsed::Stmt(self.parse_named_expression()),
        }
    }

    // ---------------------------------------------------------------- statements

    fn parse_const_or_discard(&mut self) -> Stmt {
        let token = self.advance().expect("current token");
        if token.text == "_" {
            let target = Expr::new(ExprKind::Discard, token.span);
            let op = self.match_assignment();
            let value = self.parse_expression(0);
            self.match_eof();
            return Stmt {
                kind: StmtKind::Assign {
                    target,
                    op: assign_op(op.map(|token| token.kind).unwrap_or(TokenKind::Assign)),
                    value,
                    type_clause: None,
                },
                span: token.span,
                comment: None,
            };
        }

        let name = strip_prefix(&token.text, '_');
        self.match_kind(TokenKind::Assign, "`=`");
        let value = self.parse_expression(0);
        self.match_eof();
        Stmt {
            kind: StmtKind::ConstDecl { name, value },
            span: token.span,
            comment: None,
        }
    }

    fn parse_import(&mut self) -> Stmt {
        let token = self.advance().expect("current token");
        let path = self
            .match_kind(TokenKind::String, "import path")
            .map(|token| strip_quotes(&token.text))
            .unwrap_or_default();
        let alias = if self.check(TokenKind::As) {
            self.advance();
            self.match_kind(TokenKind::Ident, "import alias")
                .map(|token| token.text)
        } else {
            None
        };
        self.match_eof();
        Stmt {
            kind: StmtKind::Import { path, alias },
            span: token.span,
            comment: None,
        }
    }

    fn parse_assignment_or_decl(&mut self) -> Stmt {
        let token = self.advance().expect("current token");
        let name = strip_prefix(&token.text, '$');
        let mut type_clause = None;

        if self.check(TokenKind::Colon) {
            self.advance().expect("colon");
            let type_token = self.match_kind(TokenKind::Ident, "type name");
            let type_name = type_token.map(|token| token.text).unwrap_or_default();

            if self.check(TokenKind::LeftBracket) {
                self.advance();
                if self.check(TokenKind::RightBracket) {
                    self.advance();
                    if self.current_kind().is_assignment() {
                        type_clause = Some(TypeClause {
                            name: type_name,
                            array: true,
                        });
                    } else {
                        let span = self.current_span();
                        self.report(
                            codes::UNEXPECTED_TOKEN,
                            span,
                            "array struct field requires a fixed length such as TYPE[10]",
                        );
                        let field = StructField {
                            name,
                            field_type: FieldType {
                                name: type_name,
                                shape: ArrayShape::Dynamic,
                            },
                            span: token.span,
                        };
                        return Stmt {
                            kind: StmtKind::StructField(field),
                            span: token.span,
                            comment: None,
                        };
                    }
                } else {
                    let count = self
                        .match_kind(TokenKind::Int, "array length")
                        .map(|token| token.text)
                        .unwrap_or_default();
                    self.match_kind(TokenKind::RightBracket, "`]`");
                    self.match_eof();
                    let field = StructField {
                        name,
                        field_type: FieldType {
                            name: type_name,
                            shape: ArrayShape::Fixed(count),
                        },
                        span: token.span,
                    };
                    return Stmt {
                        kind: StmtKind::StructField(field),
                        span: token.span,
                        comment: None,
                    };
                }
            } else if self.current_kind().is_assignment() {
                type_clause = Some(TypeClause {
                    name: type_name,
                    array: false,
                });
            } else {
                self.match_eof();
                let field = StructField {
                    name,
                    field_type: FieldType {
                        name: type_name,
                        shape: ArrayShape::None,
                    },
                    span: token.span,
                };
                return Stmt {
                    kind: StmtKind::StructField(field),
                    span: token.span,
                    comment: None,
                };
            }
        }

        let target = self.parse_lhs_target(token.clone());
        let op = self.match_assignment();
        let value = self.parse_expression(0);
        self.match_eof();
        Stmt {
            kind: StmtKind::Assign {
                target,
                op: assign_op(op.map(|token| token.kind).unwrap_or(TokenKind::Assign)),
                value,
                type_clause,
            },
            span: token.span,
            comment: None,
        }
    }

    fn parse_lhs_target(&mut self, variable: Token) -> Expr {
        let mut target = Expr::new(
            ExprKind::Variable {
                name: strip_prefix(&variable.text, '$'),
            },
            variable.span,
        );

        while !self.at_end() {
            if self.check(TokenKind::LeftBracket) {
                let opening = self.advance().expect("`[`");
                let index = self.parse_expression(0);
                if self.check(TokenKind::Colon) {
                    self.report(
                        codes::UNEXPECTED_TOKEN,
                        self.current_span(),
                        "slices cannot be assignment targets",
                    );
                }
                let closing = self.match_kind(TokenKind::RightBracket, "`]`");
                let span = target
                    .span
                    .merge(closing.map(|token| token.span).unwrap_or(opening.span));
                target = Expr::new(
                    ExprKind::Index {
                        base: Box::new(target),
                        index: Box::new(index),
                    },
                    span,
                );
            } else if self.check(TokenKind::Dot) {
                self.advance();
                let field = self.match_kind(TokenKind::Ident, "field name");
                let (name, field_span) = match field {
                    Some(token) => (token.text, token.span),
                    None => (String::new(), self.current_span()),
                };
                let span = target.span.merge(field_span);
                target = Expr::new(
                    ExprKind::Field {
                        base: Box::new(target),
                        name,
                    },
                    span,
                );
            } else {
                break;
            }
        }
        target
    }

    fn parse_return(&mut self) -> Stmt {
        let token = self.advance().expect("current token");
        let value = if self.at_end() {
            None
        } else {
            Some(self.parse_expression(0))
        };
        self.match_eof();
        Stmt {
            kind: StmtKind::Return(value),
            span: token.span,
            comment: None,
        }
    }

    fn parse_for(&mut self) -> (ForSpec, Span) {
        let token = self.advance().expect("current token");
        if self.at_end() {
            return (ForSpec::Infinite, token.span);
        }

        let counter = self.match_any(
            &[TokenKind::Int, TokenKind::Const, TokenKind::Var],
            "loop counter",
        );

        if self.at_end() {
            let count = match counter {
                Some(token) => self.expr_from_token(token),
                None => Expr::error(self.eof_span()),
            };
            return (ForSpec::Count(count), token.span);
        }

        let variable = match &counter {
            Some(counter) => {
                if counter.kind != TokenKind::Var {
                    self.report(
                        codes::UNEXPECTED_TOKEN,
                        counter.span,
                        "range loops require a `$variable` counter",
                    );
                }
                strip_prefix(&counter.text, '$')
            }
            None => String::new(),
        };
        self.match_kind(TokenKind::Assign, "`=`");
        let from = self.parse_expression(0);
        self.match_kind(TokenKind::To, "`TO`");
        let to = self.parse_expression(0);
        // The .NET front end leaves trailing tokens (notably `STEP 2`)
        // unconsumed and unreported, so the loop always steps by one.
        (ForSpec::Range { variable, from, to }, token.span)
    }

    fn parse_loop_control(&mut self) -> Stmt {
        if self.check(TokenKind::Break) {
            let token = self.advance().expect("BREAK");
            if self.at_end() {
                return Stmt {
                    kind: StmtKind::Break { level: 1 },
                    span: token.span,
                    comment: None,
                };
            }
            let level_token = self.match_kind(TokenKind::Int, "break level");
            self.match_eof();
            // The lexer already reported unparsable integers.
            let level = level_token
                .and_then(|token| token.text.parse::<u32>().ok())
                .unwrap_or(1);
            Stmt {
                kind: StmtKind::Break { level },
                span: token.span,
                comment: None,
            }
        } else {
            let token = self.advance().expect("CONTINUE");
            self.match_eof();
            Stmt {
                kind: StmtKind::Continue,
                span: token.span,
                comment: None,
            }
        }
    }

    fn parse_key_statement(&mut self) -> Stmt {
        let first = self.advance().expect("current token");

        if first.kind == TokenKind::Stick {
            match self.current_kind() {
                TokenKind::Int | TokenKind::Direction => {
                    let state = self.advance().expect("stick state");
                    if self.check(TokenKind::Comma) {
                        self.advance();
                        let duration = self.match_any(
                            &[TokenKind::Int, TokenKind::Const, TokenKind::Var],
                            "duration",
                        );
                        self.match_eof();
                        let duration = match duration {
                            Some(token) => Some(self.expr_from_token(token)),
                            None => Some(Expr::error(self.eof_span())),
                        };
                        return Stmt {
                            kind: StmtKind::StickPress {
                                stick: first.text,
                                direction: state.text,
                                duration,
                            },
                            span: first.span,
                            comment: None,
                        };
                    }
                    self.match_eof();
                    return Stmt {
                        kind: StmtKind::StickAction {
                            stick: first.text,
                            direction: state.text,
                        },
                        span: first.span,
                        comment: None,
                    };
                }
                TokenKind::Reset => {
                    self.advance();
                    self.match_eof();
                    return Stmt {
                        kind: StmtKind::StickAction {
                            stick: first.text,
                            direction: "RESET".to_owned(),
                        },
                        span: first.span,
                        comment: None,
                    };
                }
                _ => {}
            }
        } else {
            if self.at_end() {
                return Stmt {
                    kind: StmtKind::KeyPress {
                        key: first.text,
                        duration: None,
                    },
                    span: first.span,
                    comment: None,
                };
            }
            if matches!(
                self.current_kind(),
                TokenKind::Int | TokenKind::Const | TokenKind::Var
            ) {
                let state = self.advance().expect("duration");
                self.match_eof();
                return Stmt {
                    kind: StmtKind::KeyPress {
                        key: first.text,
                        duration: Some(self.expr_from_token(state)),
                    },
                    span: first.span,
                    comment: None,
                };
            }
            let state = self.match_kind(TokenKind::Direction, "`UP` or `DOWN`");
            self.match_eof();
            let up = match state {
                Some(token) => {
                    let up = token.text.eq_ignore_ascii_case("UP");
                    let down = token.text.eq_ignore_ascii_case("DOWN");
                    if !up && !down {
                        self.report(
                            codes::INVALID_KEY_ACTION,
                            token.span,
                            "key state must be `UP` or `DOWN`",
                        );
                    }
                    up
                }
                None => {
                    self.report(
                        codes::INVALID_KEY_ACTION,
                        self.eof_span(),
                        "key state must be `UP` or `DOWN`",
                    );
                    false
                }
            };
            return Stmt {
                kind: StmtKind::KeyAction {
                    key: first.text,
                    direction: if up {
                        KeyDirection::Up
                    } else {
                        KeyDirection::Down
                    },
                },
                span: first.span,
                comment: None,
            };
        }

        self.report(
            codes::INVALID_KEY_ACTION,
            first.span,
            "invalid key statement",
        );
        Stmt {
            kind: StmtKind::KeyAction {
                key: first.text,
                direction: KeyDirection::Down,
            },
            span: first.span,
            comment: None,
        }
    }

    /// Parses a statement that starts with an identifier: `WAIT`, `CALL`,
    /// `PRINT`/`ALERT`, a namespace call or a plain function call.
    fn parse_named_expression(&mut self) -> Stmt {
        let Some(first) = self.match_kind(TokenKind::Ident, "identifier") else {
            // `.NET` continues with an empty bad token: report the statement
            // error when the line is exhausted and still build a call node.
            let span = self.eof_span();
            if self.at_end() {
                self.report(
                    codes::INVALID_EXPRESSION_STATEMENT,
                    span,
                    "a bare identifier is not a statement",
                );
            }
            let args = self.parse_arguments();
            self.match_eof();
            return Stmt {
                kind: StmtKind::Call {
                    namespace: None,
                    name: String::new(),
                    args,
                },
                span,
                comment: None,
            };
        };
        let span = first.span;

        if self.check(TokenKind::Dot) {
            self.advance();
            let member = self.match_kind(TokenKind::Ident, "function name");
            let args = self.parse_call_arguments();
            self.match_eof();
            return Stmt {
                kind: StmtKind::Call {
                    namespace: Some(first.text),
                    name: member.map(|token| token.text).unwrap_or_default(),
                    args,
                },
                span,
                comment: None,
            };
        }

        let lower = first.text.to_ascii_lowercase();
        match lower.as_str() {
            // `WAIT n` is the statement form; `WAIT(n)` is accepted too because
            // the language reference documents it as a call.
            "wait" => {
                if self.check(TokenKind::LeftParen) {
                    self.advance();
                    let mut args = self.parse_arguments();
                    self.match_kind(TokenKind::RightParen, "`)`");
                    if args.len() > 1 {
                        self.report(
                            codes::UNEXPECTED_TOKEN,
                            span,
                            "WAIT takes exactly one duration argument",
                        );
                    }
                    // Keep at most one argument. `truncate` is safe on an empty
                    // list (`drain(1..)` would panic on `WAIT()`).
                    args.truncate(1);
                    if args.is_empty() {
                        // `WAIT()` with no explicit duration is a call, so the
                        // runtime applies the documented default (50 ms).
                        self.match_eof();
                        return Stmt {
                            kind: StmtKind::Call {
                                namespace: None,
                                name: first.text.clone(),
                                args,
                            },
                            span,
                            comment: None,
                        };
                    }
                    let duration = args
                        .pop()
                        .unwrap_or_else(|| Expr::error(self.current_span()));
                    self.match_eof();
                    Stmt {
                        kind: StmtKind::Wait(duration),
                        span,
                        comment: None,
                    }
                } else {
                    let duration = self.match_any(
                        &[TokenKind::Int, TokenKind::Const, TokenKind::Var],
                        "duration",
                    );
                    let duration = match duration {
                        Some(token) => self.expr_from_token(token),
                        None => Expr::error(self.eof_span()),
                    };
                    self.match_eof();
                    Stmt {
                        kind: StmtKind::Wait(duration),
                        span,
                        comment: None,
                    }
                }
            }
            // `CALL name` with optional `(args)`.
            "call" => {
                let function = self.match_kind(TokenKind::Ident, "function name");
                let args = if self.check(TokenKind::LeftParen) {
                    self.parse_call_arguments()
                } else {
                    Vec::new()
                };
                self.match_eof();
                Stmt {
                    kind: StmtKind::Call {
                        namespace: None,
                        name: function.map(|token| token.text).unwrap_or_default(),
                        args,
                    },
                    span,
                    comment: None,
                }
            }
            // `PRINT`/`ALERT` are statement-only output forms. In compatible
            // mode the lexer has already turned the rest of the line into raw
            // string words and `&` separators.
            "print" | "alert" => {
                // `.NET` has no dedicated PRINT branch: a bare `PRINT` is the
                // same "invalid expression statement" as any other identifier.
                if self.at_end() {
                    self.report(
                        codes::INVALID_EXPRESSION_STATEMENT,
                        span,
                        "a bare identifier is not a statement",
                    );
                }
                let args = self.parse_call_arguments();
                // `PRINT a &` may leave a trailing separator.
                if self.check(TokenKind::BitAnd) {
                    self.advance();
                }
                self.match_eof();
                Stmt {
                    kind: StmtKind::Call {
                        namespace: None,
                        name: first.text,
                        args,
                    },
                    span,
                    comment: None,
                }
            }
            _ => self.parse_generic_call_statement(first),
        }
    }

    /// Parses `name(...)`, `name args` or `name`.
    fn parse_generic_call_statement(&mut self, first: Token) -> Stmt {
        let span = first.span;
        if self.at_end() {
            self.report(
                codes::INVALID_EXPRESSION_STATEMENT,
                span,
                "a bare identifier is not a statement",
            );
            return Stmt {
                kind: StmtKind::Call {
                    namespace: None,
                    name: first.text,
                    args: Vec::new(),
                },
                span,
                comment: None,
            };
        }

        if !self.check(TokenKind::LeftParen) && !self.options.legacy.bare_call_statements {
            self.report(
                codes::LEGACY_SYNTAX_DISABLED,
                span,
                "call statements need parentheses; enable legacy `bare_call_statements`",
            );
        }
        let args = self.parse_call_arguments();
        self.match_eof();
        Stmt {
            kind: StmtKind::Call {
                namespace: None,
                name: first.text,
                args,
            },
            span,
            comment: None,
        }
    }

    /// Parses an optional parenthesized argument list, or a bare one.
    fn parse_call_arguments(&mut self) -> Vec<Expr> {
        if self.check(TokenKind::LeftParen) {
            self.advance();
            let args = self.parse_arguments();
            self.match_kind(TokenKind::RightParen, "`)`");
            args
        } else {
            self.parse_arguments()
        }
    }

    fn parse_bare_wait(&mut self) -> Stmt {
        let token = self.advance().expect("integer");
        let value = self.int_literal(&token);
        Stmt {
            kind: StmtKind::Wait(value),
            span: token.span,
            comment: None,
        }
    }

    fn parse_extern_func(&mut self) -> Stmt {
        let token = self.advance().expect("EXTERN");
        self.match_kind(TokenKind::Func, "`FUNC`");
        let name = self.match_kind(TokenKind::Ident, "function name");
        self.match_kind(TokenKind::LeftParen, "`(`");
        let params = self.parse_parameter_list();
        self.match_kind(TokenKind::RightParen, "`)`");
        let returns = self.parse_optional_type_clause();
        let export_name = if self.check(TokenKind::As) {
            self.advance();
            self.match_kind(TokenKind::String, "export name")
                .map(|token| strip_quotes(&token.text))
        } else {
            None
        };
        self.match_kind(TokenKind::From, "`FROM`");
        let library = self
            .match_kind(TokenKind::String, "library path")
            .map(|token| strip_quotes(&token.text))
            .unwrap_or_default();
        self.match_eof();
        Stmt {
            kind: StmtKind::ExternFunc {
                name: name.map(|token| token.text).unwrap_or_default(),
                params,
                returns,
                export_name,
                library,
            },
            span: token.span,
            comment: None,
        }
    }

    fn parse_func_decl(&mut self) -> (String, Vec<Param>, Option<TypeClause>, Span) {
        let token = self.advance().expect("FUNC");
        let name = self.match_kind(TokenKind::Ident, "function name");
        let mut params = Vec::new();
        if self.check(TokenKind::LeftParen) {
            self.advance();
            params = self.parse_parameter_list();
            self.match_kind(TokenKind::RightParen, "`)`");
        }
        let returns = self.parse_optional_type_clause();
        self.match_eof();
        (
            name.map(|token| token.text).unwrap_or_default(),
            params,
            returns,
            token.span,
        )
    }

    fn parse_parameter_list(&mut self) -> Vec<Param> {
        let mut params = Vec::new();
        while !self.check(TokenKind::RightParen) && !self.at_end() {
            params.push(self.parse_parameter());
            if self.check(TokenKind::Comma) {
                self.advance();
            } else {
                break;
            }
        }
        params
    }

    fn parse_parameter(&mut self) -> Param {
        let identifier = self.match_kind(TokenKind::Var, "parameter must be a `$variable`");
        let (name, span) = match identifier {
            Some(token) => (strip_prefix(&token.text, '$'), token.span),
            None => (String::new(), self.current_span()),
        };
        let type_clause = self.parse_optional_type_clause();
        Param {
            name,
            type_clause,
            span,
        }
    }

    fn parse_optional_type_clause(&mut self) -> Option<TypeClause> {
        if self.check(TokenKind::Colon) {
            Some(self.parse_type_clause())
        } else {
            None
        }
    }

    fn parse_type_clause(&mut self) -> TypeClause {
        self.match_kind(TokenKind::Colon, "`:`");
        let identifier = self.match_kind(TokenKind::Ident, "type name");
        let mut array = false;
        if self.check(TokenKind::LeftBracket) {
            self.advance();
            self.match_kind(TokenKind::RightBracket, "`]`");
            array = true;
        }
        TypeClause {
            name: identifier.map(|token| token.text).unwrap_or_default(),
            array,
        }
    }

    // --------------------------------------------------------------- expressions

    fn parse_expression(&mut self, parent_precedence: u8) -> Expr {
        let mut left;
        let unary_precedence = self.current_kind().unary_precedence();
        if unary_precedence != 0 && unary_precedence >= parent_precedence && !self.at_end() {
            let operator = self.advance().expect("unary operator");
            let operand = self.parse_expression(unary_precedence);
            let span = operator.span.merge(operand.span);
            left = Expr::new(
                ExprKind::Unary {
                    op: unary_op(operator.kind),
                    operand: Box::new(operand),
                },
                span,
            );
        } else {
            left = self.parse_primary();
        }

        while !self.at_end() {
            let precedence = self.current_kind().binary_precedence();
            if precedence == 0 || precedence <= parent_precedence {
                break;
            }
            let operator = self.advance().expect("binary operator");
            let right = self.parse_expression(precedence);
            let span = left.span.merge(right.span);
            left = Expr::new(
                ExprKind::Binary {
                    op: binary_op(operator.kind),
                    left: Box::new(left),
                    right: Box::new(right),
                },
                span,
            );
        }
        left
    }

    fn parse_primary(&mut self) -> Expr {
        let Some(current) = self.current().cloned() else {
            let span = self.eof_span();
            self.report(codes::UNEXPECTED_TOKEN, span, "expected an expression");
            return Expr::error(span);
        };

        match current.kind {
            TokenKind::String | TokenKind::Const => {
                let token = self.advance().expect("current token");
                let mut primary = self.expr_from_token(token.clone());
                if self.check(TokenKind::LeftParen) {
                    let opening = self.advance().expect("`(`");
                    let args = self.parse_arguments();
                    let closing = self.match_kind(TokenKind::RightParen, "`)`");
                    let span = token
                        .span
                        .merge(closing.map(|token| token.span).unwrap_or(opening.span));
                    primary = Expr::new(
                        ExprKind::Call {
                            callee: Callee::Expr(Box::new(primary)),
                            args,
                        },
                        span,
                    );
                }
                self.parse_postfix_chain(primary)
            }
            TokenKind::Var | TokenKind::ExternVar => {
                let token = self.advance().expect("current token");
                let mut primary = self.expr_from_token(token.clone());
                if self.check(TokenKind::LeftParen) {
                    let opening = self.advance().expect("`(`");
                    let args = self.parse_arguments();
                    let closing = self.match_kind(TokenKind::RightParen, "`)`");
                    let span = token
                        .span
                        .merge(closing.map(|token| token.span).unwrap_or(opening.span));
                    primary = Expr::new(
                        ExprKind::Call {
                            callee: Callee::Expr(Box::new(primary)),
                            args,
                        },
                        span,
                    );
                }
                self.parse_postfix_chain(primary)
            }
            TokenKind::LeftBracket => {
                let primary = self.parse_array_literal();
                self.parse_postfix_chain(primary)
            }
            TokenKind::LeftParen => {
                let opening = self.advance().expect("`(`");
                let expression = self.parse_expression(0);
                let closing = self.match_kind(TokenKind::RightParen, "`)`");
                let span = opening
                    .span
                    .merge(closing.map(|token| token.span).unwrap_or(opening.span));
                let primary = Expr::new(ExprKind::Parenthesized(Box::new(expression)), span);
                self.parse_postfix_chain(primary)
            }
            TokenKind::Ident => {
                let primary = if self.peek_kind(1) == TokenKind::OpenBrace {
                    self.parse_struct_init()
                } else {
                    self.parse_call_expression()
                };
                self.parse_postfix_chain(primary)
            }
            TokenKind::Int | TokenKind::Number => {
                let token = self.advance().expect("number");
                self.numeric_literal(&token)
            }
            TokenKind::True | TokenKind::False => {
                let token = self.advance().expect("boolean");
                Expr::new(
                    ExprKind::Literal(Literal::Bool(token.kind == TokenKind::True)),
                    token.span,
                )
            }
            _ => {
                let token = self.advance().expect("current token");
                self.report(
                    codes::UNEXPECTED_TOKEN,
                    token.span,
                    format!("expected an expression but found '{}'", token.text),
                );
                Expr::error(token.span)
            }
        }
    }

    fn parse_postfix_chain(&mut self, mut expression: Expr) -> Expr {
        while !self.at_end() {
            if self.check(TokenKind::LeftBracket) {
                expression = self.parse_slice_expression(expression);
            } else if self.check(TokenKind::Dot) {
                self.advance();
                let field = self.match_kind(TokenKind::Ident, "field name");
                let (name, field_span) = match field {
                    Some(token) => (token.text, token.span),
                    None => (String::new(), self.current_span()),
                };
                let span = expression.span.merge(field_span);
                expression = Expr::new(
                    ExprKind::Field {
                        base: Box::new(expression),
                        name,
                    },
                    span,
                );
            } else {
                break;
            }
        }
        expression
    }

    fn parse_struct_init(&mut self) -> Expr {
        let name = self.match_kind(TokenKind::Ident, "struct name");
        let opening = self.match_kind(TokenKind::OpenBrace, "`{`");
        let closing = self.match_kind(TokenKind::CloseBrace, "`}`");
        let (name, name_span) = match name {
            Some(token) => (token.text, token.span),
            None => (String::new(), self.current_span()),
        };
        let span = name_span.merge(
            closing
                .map(|token| token.span)
                .unwrap_or_else(|| opening.map(|token| token.span).unwrap_or(name_span)),
        );
        Expr::new(ExprKind::StructInit { name }, span)
    }

    fn parse_call_expression(&mut self) -> Expr {
        let identifier = self.match_kind(TokenKind::Ident, "function name");
        let (name, name_span) = match identifier {
            Some(token) => (token.text, token.span),
            None => (String::new(), self.current_span()),
        };

        if self.check(TokenKind::Dot) {
            self.advance();
            let member = self.match_kind(TokenKind::Ident, "function name");
            self.match_kind(TokenKind::LeftParen, "`(`");
            let args = self.parse_arguments();
            let closing = self.match_kind(TokenKind::RightParen, "`)`");
            return Expr::new(
                ExprKind::Call {
                    callee: Callee::Name {
                        namespace: Some(name),
                        name: member.map(|token| token.text).unwrap_or_default(),
                    },
                    args,
                },
                name_span.merge(closing.map(|token| token.span).unwrap_or(name_span)),
            );
        }

        self.match_kind(TokenKind::LeftParen, "`(`");
        let args = self.parse_arguments();
        let closing = self.match_kind(TokenKind::RightParen, "`)`");
        Expr::new(
            ExprKind::Call {
                callee: Callee::Name {
                    namespace: None,
                    name,
                },
                args,
            },
            name_span.merge(closing.map(|token| token.span).unwrap_or(name_span)),
        )
    }

    fn parse_arguments(&mut self) -> Vec<Expr> {
        let mut args = Vec::new();
        while !self.check(TokenKind::RightParen) && !self.at_end() {
            args.push(self.parse_expression(0));
            if self.check(TokenKind::Comma) {
                self.advance();
            } else {
                break;
            }
        }
        args
    }

    fn parse_array_literal(&mut self) -> Expr {
        let opening = self.match_kind(TokenKind::LeftBracket, "`[`");
        let mut elements = Vec::new();
        let mut parse_next = true;
        while parse_next && !self.check(TokenKind::RightBracket) && !self.at_end() {
            elements.push(self.parse_array_element());
            if self.check(TokenKind::Comma) {
                self.advance();
            } else {
                parse_next = false;
            }
        }
        let closing = self.match_kind(TokenKind::RightBracket, "`]`");

        let mut end = closing
            .map(|token| token.span.end)
            .unwrap_or_else(|| self.current_span().end);
        let element_type = if self.check(TokenKind::Ident) {
            match self.advance() {
                Some(token) => {
                    end = token.span.end;
                    Some(token.text)
                }
                None => None,
            }
        } else {
            None
        };

        let start = opening.map(|token| token.span.start).unwrap_or_default();
        Expr::new(
            ExprKind::ArrayLiteral {
                elements,
                element_type,
            },
            Span::new(start, end),
        )
    }

    fn parse_array_element(&mut self) -> Expr {
        if self.check(TokenKind::Sub)
            && matches!(self.peek_kind(1), TokenKind::Int | TokenKind::Number)
        {
            let operator = self.advance().expect("`-`");
            let operand = self.parse_numeric_literal();
            let span = operator.span.merge(operand.span);
            return Expr::new(
                ExprKind::Unary {
                    op: UnaryOp::Neg,
                    operand: Box::new(operand),
                },
                span,
            );
        }

        match self.current_kind() {
            TokenKind::Int | TokenKind::Number => self.parse_numeric_literal(),
            TokenKind::String | TokenKind::True | TokenKind::False => {
                let token = self.advance().expect("constant");
                self.expr_from_token(token)
            }
            TokenKind::Const => {
                let token = self.advance().expect("constant");
                if is_special_const(&token.text) {
                    self.report(
                        codes::ARRAY_CONSTANT_REQUIRED,
                        token.span,
                        format!(
                            "array element '{}' is resolved at run time, not a compile-time constant",
                            token.text
                        ),
                    );
                    Expr::error(token.span)
                } else {
                    self.expr_from_token(token)
                }
            }
            _ => {
                let token = self.advance().expect("element");
                self.report(
                    codes::ARRAY_CONSTANT_REQUIRED,
                    token.span,
                    "array literals only accept compile-time constants",
                );
                Expr::error(token.span)
            }
        }
    }

    fn parse_numeric_literal(&mut self) -> Expr {
        let token = self.advance().expect("number");
        self.numeric_literal(&token)
    }

    /// Builds a numeric literal. Malformed or out-of-range values were already
    /// reported by the lexer, so this only supplies a zero fallback.
    fn numeric_literal(&mut self, token: &Token) -> Expr {
        let value = if token.kind == TokenKind::Int {
            Literal::Int(token.text.parse::<i32>().unwrap_or_default())
        } else {
            Literal::Float(token.text.parse::<f64>().unwrap_or_default())
        };
        Expr::new(ExprKind::Literal(value), token.span)
    }

    fn int_literal(&mut self, token: &Token) -> Expr {
        let value = token.text.parse::<i32>().unwrap_or_default();
        Expr::new(ExprKind::Literal(Literal::Int(value)), token.span)
    }

    fn parse_slice_expression(&mut self, base: Expr) -> Expr {
        let opening = self.match_kind(TokenKind::LeftBracket, "`[`");
        let omitted_start = self.check(TokenKind::Colon);
        let start = if omitted_start {
            None
        } else {
            Some(self.parse_expression(0))
        };

        if self.check(TokenKind::RightBracket) {
            let closing = self.advance().expect("`]`");
            let index = start.unwrap_or_else(|| {
                Expr::new(
                    ExprKind::Literal(Literal::Int(0)),
                    opening.map(|token| token.span).unwrap_or(closing.span),
                )
            });
            let span = base.span.merge(closing.span);
            return Expr::new(
                ExprKind::Index {
                    base: Box::new(base),
                    index: Box::new(index),
                },
                span,
            );
        }

        self.match_kind(TokenKind::Colon, "`:`");
        let end = if self.check(TokenKind::RightBracket) {
            None
        } else {
            Some(self.parse_expression(0))
        };
        let closing = self.match_kind(TokenKind::RightBracket, "`]`");
        let span = base.span.merge(
            closing
                .map(|token| token.span)
                .unwrap_or_else(|| self.current_span()),
        );
        Expr::new(
            ExprKind::Slice {
                base: Box::new(base),
                start: start.map(Box::new),
                end: end.map(Box::new),
            },
            span,
        )
    }

    fn expr_from_token(&mut self, token: Token) -> Expr {
        match token.kind {
            TokenKind::String => Expr::new(ExprKind::Literal(Literal::Str(token.text)), token.span),
            TokenKind::Int => self.numeric_literal(&token),
            TokenKind::Number => self.numeric_literal(&token),
            TokenKind::Const => {
                if token.text == "__FILE__" {
                    Expr::new(
                        ExprKind::Literal(Literal::Str(self.source.directory())),
                        token.span,
                    )
                } else if is_special_const(&token.text) {
                    Expr::new(ExprKind::RuntimeValue { name: token.text }, token.span)
                } else {
                    Expr::new(
                        ExprKind::Constant {
                            name: strip_prefix(&token.text, '_'),
                        },
                        token.span,
                    )
                }
            }
            TokenKind::Var => Expr::new(
                ExprKind::Variable {
                    name: strip_prefix(&token.text, '$'),
                },
                token.span,
            ),
            TokenKind::ExternVar => Expr::new(
                ExprKind::ImageLabel {
                    name: strip_prefix(&token.text, '@'),
                },
                token.span,
            ),
            TokenKind::True | TokenKind::False => Expr::new(
                ExprKind::Literal(Literal::Bool(token.kind == TokenKind::True)),
                token.span,
            ),
            _ => {
                self.report(
                    codes::UNEXPECTED_TOKEN,
                    token.span,
                    format!("expected an expression but found '{}'", token.text),
                );
                Expr::error(token.span)
            }
        }
    }

    // -------------------------------------------------------------------- cursor

    fn line_len(&self) -> usize {
        self.end.saturating_sub(self.start)
    }

    fn at_end(&self) -> bool {
        self.start + self.pos >= self.end
    }

    fn current(&self) -> Option<&Token> {
        let index = self.start + self.pos;
        (index < self.end).then(|| &self.tokens[index])
    }

    fn current_kind(&self) -> TokenKind {
        self.current()
            .map(|token| token.kind)
            .unwrap_or(TokenKind::Eof)
    }

    fn peek_kind(&self, offset: usize) -> TokenKind {
        let index = self.start + self.pos + offset;
        if index < self.end {
            self.tokens[index].kind
        } else {
            TokenKind::Eof
        }
    }

    fn advance(&mut self) -> Option<Token> {
        let token = self.current().cloned();
        if token.is_some() {
            self.pos += 1;
        }
        token
    }

    fn check(&self, kind: TokenKind) -> bool {
        self.current_kind() == kind
    }

    fn match_kind(&mut self, kind: TokenKind, expected: &str) -> Option<Token> {
        if self.current_kind() == kind {
            return self.advance();
        }
        let span = self.current_span();
        let found = self
            .current()
            .map(|token| token.text.clone())
            .unwrap_or_default();
        self.report(
            codes::UNEXPECTED_TOKEN,
            span,
            if found.is_empty() {
                format!("expected {expected} but reached end of line")
            } else {
                format!("expected {expected} but found '{found}'")
            },
        );
        // The .NET front end consumes the offending token before returning the
        // bad token, so recovery stays in sync with its diagnostics.
        self.advance();
        None
    }

    fn match_any(&mut self, kinds: &[TokenKind], expected: &str) -> Option<Token> {
        if kinds.contains(&self.current_kind()) {
            return self.advance();
        }
        let span = self.current_span();
        let found = self
            .current()
            .map(|token| token.text.clone())
            .unwrap_or_default();
        self.report(
            codes::UNEXPECTED_TOKEN,
            span,
            if found.is_empty() {
                format!("expected {expected} but reached end of line")
            } else {
                format!("expected {expected} but found '{found}'")
            },
        );
        None
    }

    fn match_assignment(&mut self) -> Option<Token> {
        if self.current_kind().is_assignment() {
            return self.advance();
        }
        let span = self.current_span();
        let found = self
            .current()
            .map(|token| token.text.clone())
            .unwrap_or_default();
        self.report(
            codes::UNEXPECTED_TOKEN,
            span,
            if found.is_empty() {
                "expected an assignment operator but reached end of line".to_owned()
            } else {
                format!("expected an assignment operator but found '{found}'")
            },
        );
        self.advance()
    }

    fn match_eof(&mut self) {
        if let Some(token) = self.current() {
            let (span, text) = (token.span, token.text.clone());
            self.report(
                codes::INVALID_EOF,
                span,
                format!("unexpected token '{text}' after statement"),
            );
        }
    }

    fn current_span(&self) -> Span {
        self.current()
            .map(|token| token.span)
            .unwrap_or_else(|| self.eof_span())
    }

    fn eof_span(&self) -> Span {
        if self.end > self.start {
            self.tokens[self.end - 1].span
        } else if self.end < self.tokens.len() {
            self.tokens[self.end].span
        } else {
            Span::empty(self.source.text().len())
        }
    }

    fn line_span(&self, start: usize, end: usize) -> Span {
        if end > start {
            self.tokens[start].span
        } else if end < self.tokens.len() {
            self.tokens[end].span
        } else {
            Span::empty(self.source.text().len())
        }
    }

    fn report(&mut self, code: &'static str, span: Span, message: impl Into<String>) {
        self.diagnostics
            .push(Diagnostic::error(code, span, message));
    }
}

// ---------------------------------------------------------------- block assembly

fn push_stmt(root: &mut Vec<Stmt>, frames: &mut [Frame], stmt: Stmt) {
    if let Some(frame) = frames.last_mut() {
        frame.body.push(FrameItem::Stmt(stmt));
    } else {
        root.push(stmt);
    }
}

fn close_frame(frame: Frame) -> Stmt {
    let Frame {
        header,
        body,
        comment,
        ..
    } = frame;

    match header {
        Block::If { condition, span } => {
            let mut branches = Vec::new();
            let mut else_body: Option<Vec<Stmt>> = None;
            let mut current_condition = Some(condition);
            let mut current_span = span;
            let mut current_body = Vec::new();

            for item in body {
                match item {
                    FrameItem::Stmt(stmt) => {
                        if let Some(else_body) = &mut else_body {
                            else_body.push(stmt);
                        } else {
                            current_body.push(stmt);
                        }
                    }
                    FrameItem::Elif { condition, span } => {
                        if let Some(previous) = current_condition.take() {
                            branches.push(IfBranch {
                                condition: previous,
                                body: std::mem::take(&mut current_body),
                                span: current_span,
                            });
                            current_condition = Some(condition);
                            current_span = span;
                        }
                    }
                    FrameItem::Else => {
                        if let Some(previous) = current_condition.take() {
                            branches.push(IfBranch {
                                condition: previous,
                                body: std::mem::take(&mut current_body),
                                span: current_span,
                            });
                        }
                        else_body = Some(Vec::new());
                    }
                }
            }

            if let Some(condition) = current_condition {
                branches.push(IfBranch {
                    condition,
                    body: current_body,
                    span: current_span,
                });
            }

            Stmt {
                kind: StmtKind::If {
                    branches,
                    else_body,
                },
                span,
                comment,
            }
        }
        Block::While { condition, span } => Stmt {
            kind: StmtKind::While {
                condition,
                body: into_statements(body),
            },
            span,
            comment,
        },
        Block::Until { condition, span } => Stmt {
            kind: StmtKind::Until {
                condition,
                body: into_statements(body),
            },
            span,
            comment,
        },
        Block::For { spec, span } => Stmt {
            kind: StmtKind::For {
                spec,
                body: into_statements(body),
            },
            span,
            comment,
        },
        Block::Func {
            name,
            params,
            returns,
            span,
        } => Stmt {
            kind: StmtKind::Func {
                name,
                params,
                returns,
                body: into_statements(body),
            },
            span,
            comment,
        },
        Block::Struct { name, span } => {
            let fields = body
                .into_iter()
                .filter_map(|item| match item {
                    FrameItem::Stmt(stmt) => match stmt.kind {
                        StmtKind::StructField(field) => Some(field),
                        _ => None,
                    },
                    FrameItem::Elif { .. } | FrameItem::Else => None,
                })
                .collect();
            Stmt {
                kind: StmtKind::StructDecl { name, fields },
                span,
                comment,
            }
        }
    }
}

fn into_statements(body: Vec<FrameItem>) -> Vec<Stmt> {
    body.into_iter()
        .filter_map(|item| match item {
            FrameItem::Stmt(stmt) => Some(stmt),
            FrameItem::Elif { .. } | FrameItem::Else => None,
        })
        .collect()
}

// ---------------------------------------------------------------- small helpers

fn assign_op(kind: TokenKind) -> AssignOp {
    match kind {
        TokenKind::AddAssign => AssignOp::Add,
        TokenKind::SubAssign => AssignOp::Sub,
        TokenKind::MulAssign => AssignOp::Mul,
        TokenKind::DivAssign => AssignOp::Div,
        TokenKind::IntDivAssign => AssignOp::IntDiv,
        TokenKind::RemAssign => AssignOp::Rem,
        TokenKind::BitAndAssign => AssignOp::BitAnd,
        TokenKind::BitOrAssign => AssignOp::BitOr,
        TokenKind::XorAssign => AssignOp::Xor,
        TokenKind::ShlAssign => AssignOp::Shl,
        TokenKind::ShrAssign => AssignOp::Shr,
        _ => AssignOp::Assign,
    }
}

fn unary_op(kind: TokenKind) -> UnaryOp {
    match kind {
        TokenKind::Sub => UnaryOp::Neg,
        TokenKind::BitNot => UnaryOp::BitNot,
        TokenKind::LogicNot => UnaryOp::Not,
        _ => UnaryOp::Neg,
    }
}

fn binary_op(kind: TokenKind) -> BinaryOp {
    match kind {
        TokenKind::Add => BinaryOp::Add,
        TokenKind::Sub => BinaryOp::Sub,
        TokenKind::Mul => BinaryOp::Mul,
        TokenKind::Div => BinaryOp::Div,
        TokenKind::IntDiv => BinaryOp::IntDiv,
        TokenKind::Rem => BinaryOp::Rem,
        TokenKind::BitAnd => BinaryOp::BitAnd,
        TokenKind::BitOr => BinaryOp::BitOr,
        TokenKind::Xor => BinaryOp::Xor,
        TokenKind::Shl => BinaryOp::Shl,
        TokenKind::Shr => BinaryOp::Shr,
        TokenKind::Eq => BinaryOp::Eq,
        TokenKind::Ne => BinaryOp::Ne,
        TokenKind::Lt => BinaryOp::Lt,
        TokenKind::Le => BinaryOp::Le,
        TokenKind::Gt => BinaryOp::Gt,
        TokenKind::Ge => BinaryOp::Ge,
        TokenKind::LogicAnd => BinaryOp::LogicAnd,
        TokenKind::LogicOr => BinaryOp::LogicOr,
        TokenKind::In => BinaryOp::In,
        _ => BinaryOp::Add,
    }
}

fn strip_prefix(text: &str, prefix: char) -> String {
    text.strip_prefix(prefix).unwrap_or(text).to_owned()
}

fn strip_quotes(text: &str) -> String {
    let bytes = text.as_bytes();
    if bytes.len() >= 2
        && (bytes[0] == b'"' || bytes[0] == b'\'')
        && bytes[0] == bytes[bytes.len() - 1]
    {
        text[1..text.len() - 1].to_owned()
    } else {
        text.to_owned()
    }
}

fn is_special_const(text: &str) -> bool {
    text == "__TIME__" || text == "__APP__"
}
