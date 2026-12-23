//! Token model and lexical tables.

use crate::Span;

/// Lexical category of one token.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum TokenKind {
    /// Unrecognized character; a diagnostic was emitted.
    Bad,
    /// Line terminator.
    Newline,
    /// `# ...` comment.
    Comment,

    Ident,
    Int,
    /// Decimal literal such as `1.5`.
    Number,
    /// Quoted string, including its quotes.
    String,
    /// `_NAME` constant or the `_` discard.
    Const,
    /// `$NAME` variable.
    Var,
    /// `@NAME` image label.
    ExternVar,

    Assign,
    Add,
    Sub,
    Mul,
    Div,
    /// Integer division `\`.
    IntDiv,
    Rem,
    BitAnd,
    BitOr,
    Xor,
    Shl,
    Shr,
    AddAssign,
    SubAssign,
    MulAssign,
    DivAssign,
    IntDivAssign,
    RemAssign,
    BitAndAssign,
    BitOrAssign,
    XorAssign,
    ShlAssign,
    ShrAssign,
    BitNot,

    Eq,
    Ne,
    Lt,
    Gt,
    Le,
    Ge,

    LogicAnd,
    LogicOr,
    LogicNot,

    LeftParen,
    RightParen,
    LeftBracket,
    RightBracket,
    OpenBrace,
    CloseBrace,
    Comma,
    Dot,
    Colon,

    /// `STRUCT`
    Struct,
    /// `IMPORT`
    Import,
    /// `AS`
    As,
    /// `IF`
    If,
    /// `ELIF`
    Elif,
    /// `ELSE`
    Else,
    /// `ENDIF`
    EndIf,
    /// `WHILE`
    While,
    /// `UNTIL`
    Until,
    /// `FOR`
    For,
    /// `TO`
    To,
    /// `IN`
    In,
    /// `STEP`
    Step,
    /// `BREAK`
    Break,
    /// `CONTINUE`
    Continue,
    /// `NEXT`
    Next,
    /// `FUNC`
    Func,
    /// `RETURN`
    Return,
    /// `ENDFUNC`
    EndFunc,
    /// `EXTERN`
    Extern,
    /// `FROM`
    From,
    /// `END`
    End,
    /// `true`
    True,
    /// `false`
    False,

    /// `RESET`
    Reset,
    /// `LS` / `RS`
    Stick,
    /// `A`, `B`, `ZL`, ...
    Button,
    /// `UP`, `DOWN`, `UPLEFT`, ...
    Direction,

    /// End of input.
    Eof,
}

impl TokenKind {
    /// Precedence of a prefix operator; `0` when `self` is not unary.
    pub fn unary_precedence(self) -> u8 {
        match self {
            Self::Sub | Self::BitNot | Self::LogicNot => 6,
            _ => 0,
        }
    }

    /// Precedence of an infix operator; `0` when `self` is not binary.
    pub fn binary_precedence(self) -> u8 {
        match self {
            Self::Mul
            | Self::Div
            | Self::IntDiv
            | Self::Rem
            | Self::BitAnd
            | Self::Shl
            | Self::Shr => 5,
            Self::Add | Self::Sub | Self::BitOr | Self::Xor => 4,
            Self::Eq | Self::Ne | Self::Lt | Self::Le | Self::Gt | Self::Ge | Self::In => 3,
            Self::LogicAnd => 2,
            Self::LogicOr => 1,
            _ => 0,
        }
    }

    /// True for `+=`, `-=`, ... but not plain `=`.
    pub fn is_augmented_assignment(self) -> bool {
        matches!(
            self,
            Self::AddAssign
                | Self::SubAssign
                | Self::MulAssign
                | Self::DivAssign
                | Self::IntDivAssign
                | Self::RemAssign
                | Self::BitAndAssign
                | Self::BitOrAssign
                | Self::XorAssign
                | Self::ShlAssign
                | Self::ShrAssign
        )
    }

    /// True for `=` and every compound assignment.
    pub fn is_assignment(self) -> bool {
        matches!(self, Self::Assign) || self.is_augmented_assignment()
    }
}

/// One token with its original (or normalized keyword) text.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Token {
    /// Lexical category.
    pub kind: TokenKind,
    /// Token text. Keywords are normalized to their canonical case, strings
    /// keep their quotes, and identifiers preserve the source spelling.
    pub text: String,
    /// Byte range in the source.
    pub span: Span,
}

impl Token {
    /// Creates a token.
    pub fn new(kind: TokenKind, text: impl Into<String>, span: Span) -> Self {
        Self {
            kind,
            text: text.into(),
            span,
        }
    }

    /// True when this token is a keyword, logic word or literal keyword.
    pub fn is_keyword(&self) -> bool {
        self.kind.is_keyword()
    }
}

impl TokenKind {
    /// True for reserved words and literal keywords.
    pub fn is_keyword(self) -> bool {
        matches!(
            self,
            Self::Struct
                | Self::Import
                | Self::As
                | Self::If
                | Self::Elif
                | Self::Else
                | Self::EndIf
                | Self::While
                | Self::Until
                | Self::For
                | Self::To
                | Self::In
                | Self::Step
                | Self::Break
                | Self::Continue
                | Self::Next
                | Self::Func
                | Self::Return
                | Self::EndFunc
                | Self::Extern
                | Self::From
                | Self::End
                | Self::True
                | Self::False
                | Self::LogicAnd
                | Self::LogicOr
                | Self::LogicNot
                | Self::Reset
        )
    }
}

/// Reserved words, keyed by lowercase spelling.
pub(crate) const KEYWORDS: &[(&str, TokenKind)] = &[
    ("import", TokenKind::Import),
    ("if", TokenKind::If),
    ("elif", TokenKind::Elif),
    ("else", TokenKind::Else),
    ("endif", TokenKind::EndIf),
    ("while", TokenKind::While),
    ("until", TokenKind::Until),
    ("end", TokenKind::End),
    ("for", TokenKind::For),
    ("to", TokenKind::To),
    ("in", TokenKind::In),
    ("step", TokenKind::Step),
    ("break", TokenKind::Break),
    ("continue", TokenKind::Continue),
    ("next", TokenKind::Next),
    ("func", TokenKind::Func),
    ("endfunc", TokenKind::EndFunc),
    ("return", TokenKind::Return),
    ("reset", TokenKind::Reset),
    ("extern", TokenKind::Extern),
    ("as", TokenKind::As),
    ("from", TokenKind::From),
    ("struct", TokenKind::Struct),
];

/// Logic words, keyed by lowercase spelling.
pub(crate) const LOGIC_WORDS: &[(&str, TokenKind)] = &[
    ("and", TokenKind::LogicAnd),
    ("or", TokenKind::LogicOr),
    ("not", TokenKind::LogicNot),
];

/// Canonical uppercase spellings of gamepad buttons.
pub(crate) const GAMEPAD_BUTTONS: &[&str] = &[
    "A", "B", "X", "Y", "L", "R", "ZL", "ZR", "MINUS", "PLUS", "HOME", "CAPTURE", "LCLICK",
    "RCLICK",
];

/// Canonical uppercase spellings of sticks.
pub(crate) const STICKS: &[&str] = &["LS", "RS"];

/// Canonical uppercase spellings of stick directions.
pub(crate) const DIRECTIONS: &[&str] = &[
    "UP",
    "DOWN",
    "LEFT",
    "RIGHT",
    "DOWNLEFT",
    "DOWNRIGHT",
    "UPLEFT",
    "UPRIGHT",
];

/// Looks up a reserved word.
pub(crate) fn keyword(lowercase: &str) -> Option<TokenKind> {
    KEYWORDS
        .iter()
        .find_map(|(word, kind)| (*word == lowercase).then_some(*kind))
}

/// Looks up a logic word.
pub(crate) fn logic_word(lowercase: &str) -> Option<TokenKind> {
    LOGIC_WORDS
        .iter()
        .find_map(|(word, kind)| (*word == lowercase).then_some(*kind))
}

/// True when `word` is the canonical uppercase form of a gamepad button.
pub(crate) fn is_gamepad_button(word: &str) -> bool {
    GAMEPAD_BUTTONS.contains(&word)
}

/// True when `word` is the canonical uppercase form of a stick.
pub(crate) fn is_stick(word: &str) -> bool {
    STICKS.contains(&word)
}

/// True when `word` is the canonical uppercase form of a direction.
pub(crate) fn is_direction(word: &str) -> bool {
    DIRECTIONS.contains(&word)
}
