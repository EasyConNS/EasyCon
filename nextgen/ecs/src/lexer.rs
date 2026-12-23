//! Lexer for ECS source text.

use crate::diagnostic::codes;
use crate::options::SyntaxOptions;
use crate::token::{is_direction, is_gamepad_button, is_stick, keyword, logic_word};
use crate::{Diagnostic, SourceText, Span, Token, TokenKind};

pub(crate) fn tokenize(
    source: &SourceText,
    options: &SyntaxOptions,
) -> (Vec<Token>, Vec<Diagnostic>) {
    let mut lexer = Lexer {
        text: source.text(),
        pos: 0,
        options: *options,
        tokens: Vec::new(),
        diagnostics: Vec::new(),
        expect_equal_after_if: false,
        expect_ident: false,
    };
    lexer.run();
    (lexer.tokens, lexer.diagnostics)
}

struct Lexer<'a> {
    text: &'a str,
    pos: usize,
    options: SyntaxOptions,
    tokens: Vec<Token>,
    diagnostics: Vec<Diagnostic>,
    /// `=` on the current line follows `IF`/`ELIF` and means equality.
    expect_equal_after_if: bool,
    /// The previous token was `.`; the next word is always an identifier.
    expect_ident: bool,
}

impl Lexer<'_> {
    fn run(&mut self) {
        loop {
            self.skip_whitespace();
            let Some(current) = self.current() else {
                break;
            };
            match current {
                '#' => self.read_comment(),
                '0'..='9' => self.read_number(),
                '"' | '\'' => self.read_string(),
                '_' | '$' | '@' => self.read_variable(),
                other if is_identifier_start(other) => self.read_identifier(),
                _ => self.read_symbol(),
            }
        }
        self.tokens.push(Token::new(
            TokenKind::Eof,
            String::new(),
            Span::empty(self.pos),
        ));
    }

    fn current(&self) -> Option<char> {
        self.text[self.pos..].chars().next()
    }

    fn peek(&self, offset: usize) -> Option<char> {
        self.text[self.pos..].chars().nth(offset)
    }

    fn bump(&mut self) -> Option<char> {
        let current = self.current()?;
        self.pos += current.len_utf8();
        Some(current)
    }

    fn span_from(&self, start: usize) -> Span {
        Span::new(start, self.pos)
    }

    fn push(&mut self, kind: TokenKind, text: impl Into<String>, span: Span) {
        self.tokens.push(Token::new(kind, text, span));
        if kind == TokenKind::Ident
            && self.options.legacy.print_word_arguments
            && self.is_line_start()
            && self
                .tokens
                .last()
                .is_some_and(|token| is_print_like(&token.text))
        {
            self.read_print_arguments();
        }
    }

    fn is_line_start(&self) -> bool {
        match self.tokens.len().checked_sub(2) {
            Some(index) => self.tokens[index].kind == TokenKind::Newline,
            None => true,
        }
    }

    fn skip_whitespace(&mut self) {
        loop {
            let Some(current) = self.current() else {
                return;
            };
            if is_line_break(current) {
                let start = self.pos;
                self.bump();
                if current == '\r' && self.current() == Some('\n') {
                    self.bump();
                }
                let span = self.span_from(start);
                self.push(TokenKind::Newline, "\n", span);
                self.expect_equal_after_if = false;
            } else if current.is_whitespace() {
                self.bump();
            } else {
                return;
            }
        }
    }

    fn read_comment(&mut self) {
        let start = self.pos;
        self.bump();
        while let Some(current) = self.current() {
            if is_line_break(current) {
                break;
            }
            self.bump();
        }
        let text = self.text[start..self.pos].trim().to_owned();
        self.push(TokenKind::Comment, text, self.span_from(start));
    }

    fn read_number(&mut self) {
        let start = self.pos;
        while self
            .current()
            .is_some_and(|current| current.is_ascii_digit())
        {
            self.bump();
        }
        if self.current() == Some('.') && self.peek(1).is_some_and(|next| next.is_ascii_digit()) {
            self.bump();
            while self
                .current()
                .is_some_and(|current| current.is_ascii_digit())
            {
                self.bump();
            }
        }

        let text = self.text[start..self.pos].to_owned();
        let span = self.span_from(start);
        if text.contains('.') {
            if text.parse::<f64>().is_err() {
                self.report_invalid_number(span, &text);
            }
            self.push(TokenKind::Number, text, span);
        } else {
            if text.parse::<i32>().is_err() {
                self.report_invalid_number(span, &text);
            }
            self.push(TokenKind::Int, text, span);
        }
    }

    fn read_string(&mut self) {
        let start = self.pos;
        let quote = self.bump().unwrap_or('"');
        let mut value = String::new();
        value.push(quote);
        let mut terminated = false;

        while let Some(current) = self.current() {
            if current == quote {
                value.push(current);
                self.bump();
                terminated = true;
                break;
            }
            if is_line_break(current) {
                break;
            }
            if current == '\\' {
                value.push(current);
                self.bump();
                if let Some(next) = self.current() {
                    value.push(next);
                    self.bump();
                }
                continue;
            }
            value.push(current);
            self.bump();
        }

        if !terminated {
            self.report(
                codes::UNTERMINATED_STRING,
                self.span_from(start),
                "string literal has no closing quote",
            );
        }
        self.push(TokenKind::String, value, self.span_from(start));
    }

    fn read_variable(&mut self) {
        let start = self.pos;
        let Some(sigil) = self.bump() else {
            return;
        };
        if sigil == '$' && self.current() == Some('$') {
            self.bump();
        }
        while self.current().is_some_and(is_identifier_char) {
            self.bump();
        }

        let text = self.text[start..self.pos].to_owned();
        let kind = match sigil {
            '_' => TokenKind::Const,
            '$' => TokenKind::Var,
            _ => TokenKind::ExternVar,
        };
        self.push(kind, text, self.span_from(start));
    }

    /// Reads the remainder of a `PRINT`/`ALERT` line as raw words and `&`
    /// separators. This is the historical string interpolation syntax.
    fn read_print_arguments(&mut self) {
        while let Some(current) = self.current() {
            if is_line_break(current) {
                break;
            }
            if current.is_whitespace() {
                self.bump();
                continue;
            }

            let start = self.pos;
            if current == '&' {
                self.bump();
                self.push(TokenKind::BitAnd, "&", self.span_from(start));
                continue;
            }
            if matches!(current, '$' | '_' | '@') {
                self.read_variable();
                continue;
            }

            while let Some(current) = self.current() {
                if current == '&' || is_line_break(current) {
                    break;
                }
                self.bump();
            }
            let raw = &self.text[start..self.pos];
            let trimmed = raw.trim().to_owned();
            if !trimmed.is_empty() {
                let leading = raw.len() - raw.trim_start().len();
                let text_start = start + leading;
                let span = Span::new(text_start, text_start + trimmed.len());
                self.push(TokenKind::String, trimmed, span);
            }
        }
    }

    fn read_identifier(&mut self) {
        let start = self.pos;
        while self.current().is_some_and(is_identifier_char) {
            self.bump();
        }
        let word = self.text[start..self.pos].to_owned();
        self.classify_identifier(word, self.span_from(start));
    }

    fn classify_identifier(&mut self, word: String, span: Span) {
        let all_upper = word.chars().all(|current| current.is_uppercase());
        let all_lower = word.chars().all(|current| current.is_lowercase());
        let lower = word.to_ascii_lowercase();
        let legacy = self.options.legacy;

        // Boolean literals are recognized in any case so recovery can report
        // a useful error; only the all-lowercase spelling is valid.
        if lower == "true" || lower == "false" {
            if !all_lower {
                self.report(
                    codes::KEYWORD_MUST_BE_LOWERCASE,
                    span,
                    format!("boolean literal '{word}' must be all lowercase"),
                );
            }
            let kind = if lower == "true" {
                TokenKind::True
            } else {
                TokenKind::False
            };
            self.push(kind, lower.to_ascii_uppercase(), span);
            return;
        }

        if legacy.lenient_keyword_case {
            if all_upper || all_lower {
                if let Some(kind) = keyword(&lower) {
                    self.push(kind, lower.to_ascii_uppercase(), span);
                    self.mark_condition_keyword(kind);
                    return;
                }
                if let Some(kind) = logic_word(&lower) {
                    self.push(kind, lower, span);
                    return;
                }
            }
        } else if let Some(kind) = keyword(&lower) {
            if word == lower.to_ascii_uppercase() {
                self.push(kind, word, span);
                self.mark_condition_keyword(kind);
                return;
            }
        } else if let Some(kind) = logic_word(&word) {
            self.push(kind, word, span);
            return;
        }

        // After `.`, any word is a field name, even if it looks like a
        // keyword. Kept after keyword lookup to match the .NET front end.
        if self.expect_ident {
            self.expect_ident = false;
            self.push(TokenKind::Ident, word, span);
            return;
        }

        if legacy.lenient_keyword_case {
            if all_upper || all_lower {
                let upper = word.to_ascii_uppercase();
                if is_gamepad_button(&upper) {
                    self.push(TokenKind::Button, upper, span);
                    return;
                }
                if is_stick(&upper) {
                    self.push(TokenKind::Stick, upper, span);
                    return;
                }
                if is_direction(&upper) {
                    self.push(TokenKind::Direction, upper, span);
                    return;
                }
            }
        } else {
            if is_gamepad_button(&word) {
                self.push(TokenKind::Button, word, span);
                return;
            }
            if is_stick(&word) {
                self.push(TokenKind::Stick, word, span);
                return;
            }
            if is_direction(&word) {
                self.push(TokenKind::Direction, word, span);
                return;
            }
        }

        self.push(TokenKind::Ident, word, span);
    }

    fn mark_condition_keyword(&mut self, kind: TokenKind) {
        if matches!(kind, TokenKind::If | TokenKind::Elif)
            && self.options.legacy.equals_in_condition
        {
            self.expect_equal_after_if = true;
        }
    }

    fn read_symbol(&mut self) {
        let start = self.pos;
        let Some(current) = self.bump() else {
            return;
        };
        let next = self.current();

        macro_rules! token {
            ($kind:expr, $text:expr) => {{
                self.push($kind, $text, self.span_from(start));
            }};
        }

        match current {
            '=' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::Eq, "==");
                } else if self.expect_equal_after_if {
                    self.expect_equal_after_if = false;
                    token!(TokenKind::Eq, "=");
                } else {
                    token!(TokenKind::Assign, "=");
                }
            }
            '+' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::AddAssign, "+=");
                } else {
                    token!(TokenKind::Add, "+");
                }
            }
            '-' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::SubAssign, "-=");
                } else {
                    token!(TokenKind::Sub, "-");
                }
            }
            '*' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::MulAssign, "*=");
                } else {
                    token!(TokenKind::Mul, "*");
                }
            }
            '/' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::DivAssign, "/=");
                } else {
                    token!(TokenKind::Div, "/");
                }
            }
            '\\' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::IntDivAssign, "\\=");
                } else {
                    token!(TokenKind::IntDiv, "\\");
                }
            }
            '%' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::RemAssign, "%=");
                } else {
                    token!(TokenKind::Rem, "%");
                }
            }
            '^' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::XorAssign, "^=");
                } else {
                    token!(TokenKind::Xor, "^");
                }
            }
            '&' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::BitAndAssign, "&=");
                } else {
                    token!(TokenKind::BitAnd, "&");
                }
            }
            '|' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::BitOrAssign, "|=");
                } else {
                    token!(TokenKind::BitOr, "|");
                }
            }
            '!' => {
                if next == Some('=') {
                    self.bump();
                    token!(TokenKind::Ne, "!=");
                } else {
                    self.report(
                        codes::BAD_CHARACTER,
                        self.span_from(start),
                        "unrecognized character '!'",
                    );
                    token!(TokenKind::Bad, "!");
                }
            }
            '>' => {
                if next == Some('>') {
                    self.bump();
                    if self.current() == Some('=') {
                        self.bump();
                        token!(TokenKind::ShrAssign, ">>=");
                    } else {
                        token!(TokenKind::Shr, ">>");
                    }
                } else if next == Some('=') {
                    self.bump();
                    token!(TokenKind::Ge, ">=");
                } else {
                    token!(TokenKind::Gt, ">");
                }
            }
            '<' => {
                if next == Some('<') {
                    self.bump();
                    if self.current() == Some('=') {
                        self.bump();
                        token!(TokenKind::ShlAssign, "<<=");
                    } else {
                        token!(TokenKind::Shl, "<<");
                    }
                } else if next == Some('=') {
                    self.bump();
                    token!(TokenKind::Le, "<=");
                } else {
                    token!(TokenKind::Lt, "<");
                }
            }
            '~' => token!(TokenKind::BitNot, "~"),
            ',' => token!(TokenKind::Comma, ","),
            '(' => token!(TokenKind::LeftParen, "("),
            ')' => token!(TokenKind::RightParen, ")"),
            '[' => token!(TokenKind::LeftBracket, "["),
            ']' => token!(TokenKind::RightBracket, "]"),
            '{' => token!(TokenKind::OpenBrace, "{"),
            '}' => token!(TokenKind::CloseBrace, "}"),
            ':' => token!(TokenKind::Colon, ":"),
            '.' => {
                token!(TokenKind::Dot, ".");
                self.expect_ident = true;
            }
            other => {
                self.report(
                    codes::BAD_CHARACTER,
                    self.span_from(start),
                    format!("unrecognized character '{other}'"),
                );
                token!(TokenKind::Bad, other.to_string());
            }
        }
    }

    fn report_invalid_number(&mut self, span: Span, text: &str) {
        self.report(
            codes::INVALID_NUMBER,
            span,
            format!("invalid numeric literal '{text}'"),
        );
    }

    fn report(&mut self, code: &'static str, span: Span, message: impl Into<String>) {
        self.diagnostics
            .push(Diagnostic::error(code, span, message));
    }
}

fn is_print_like(word: &str) -> bool {
    word.eq_ignore_ascii_case("print") || word.eq_ignore_ascii_case("alert")
}

fn is_line_break(current: char) -> bool {
    matches!(current, '\n' | '\r' | '\u{0085}' | '\u{2028}' | '\u{2029}')
}

fn is_identifier_start(current: char) -> bool {
    current.is_alphabetic() || current == '_' || is_cjk(current)
}

fn is_identifier_char(current: char) -> bool {
    current.is_alphanumeric() || current == '_' || is_cjk(current)
}

/// CJK ideograph ranges accepted in identifiers, mirroring the .NET lexer.
fn is_cjk(current: char) -> bool {
    matches!(
        current as u32,
        0x3400..=0x4DBF | 0x4E00..=0x9FFF | 0xF900..=0xFAFF
    )
}
