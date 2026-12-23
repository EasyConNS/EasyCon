//! Source text and byte-offset based locations.
//!
//! All spans in this crate are byte offsets into [`SourceText::text`] (UTF-8),
//! not character counts. Use [`SourceText::location`] to turn an offset into a
//! 1-based line/column pair.

/// Half-open byte range in source text.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Span {
    /// First byte of the range.
    pub start: usize,
    /// One past the last byte of the range.
    pub end: usize,
}

impl Span {
    /// Creates a span from byte offsets.
    pub const fn new(start: usize, end: usize) -> Self {
        Self { start, end }
    }

    /// Empty span at `offset`.
    pub const fn empty(offset: usize) -> Self {
        Self {
            start: offset,
            end: offset,
        }
    }

    /// Smallest span covering both inputs.
    pub fn merge(self, other: Self) -> Self {
        Self {
            start: self.start.min(other.start),
            end: self.end.max(other.end),
        }
    }

    /// Length in bytes.
    pub const fn len(self) -> usize {
        self.end.saturating_sub(self.start)
    }

    /// True when the span contains no bytes.
    pub const fn is_empty(self) -> bool {
        self.start == self.end
    }
}

/// One position in a source file.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TextLocation {
    /// 1-based line number.
    pub line: usize,
    /// 1-based column measured in Unicode scalar values.
    pub column: usize,
}

/// Immutable source text with a precomputed line index.
#[derive(Clone, Debug)]
pub struct SourceText {
    name: Option<String>,
    text: String,
    line_starts: Vec<usize>,
}

impl SourceText {
    /// Wraps `text`, removing a leading UTF-8 BOM if present.
    pub fn new(text: impl Into<String>) -> Self {
        Self::build(None, text.into())
    }

    /// Wraps `text` and associates a file name for diagnostics.
    pub fn named(name: impl Into<String>, text: impl Into<String>) -> Self {
        Self::build(Some(name.into()), text.into())
    }

    fn build(name: Option<String>, text: String) -> Self {
        // `File.ReadAllText` strips the BOM in the .NET implementation; raw
        // bytes read elsewhere may still contain it. Dropping it keeps the
        // token stream identical for both inputs.
        let text = text.strip_prefix('\u{feff}').unwrap_or(&text).to_owned();
        let mut line_starts = vec![0];
        let mut chars = text.char_indices().peekable();
        while let Some((index, ch)) = chars.next() {
            match ch {
                '\r' => {
                    if chars.peek().is_some_and(|(_, next)| *next == '\n') {
                        chars.next();
                    }
                    line_starts.push(index + 1);
                }
                '\n' => line_starts.push(index + 1),
                _ => {}
            }
        }
        Self {
            name,
            text,
            line_starts,
        }
    }

    /// Source text without the leading BOM.
    pub fn text(&self) -> &str {
        &self.text
    }

    /// File name, when the caller supplied one.
    pub fn name(&self) -> Option<&str> {
        self.name.as_deref()
    }

    /// Number of lines (a trailing newline does not create an extra line).
    pub fn line_count(&self) -> usize {
        self.line_starts.len()
    }

    /// 1-based line and column for a byte offset.
    pub fn location(&self, offset: usize) -> TextLocation {
        let offset = offset.min(self.text.len());
        let index = self.line_starts.partition_point(|start| *start <= offset);
        let line_start = self.line_starts[index.saturating_sub(1)];
        let column = self.text[line_start..offset].chars().count() + 1;
        TextLocation {
            line: index.max(1),
            column,
        }
    }

    /// Text of a 1-based line without its line terminator.
    pub fn line_text(&self, line: usize) -> Option<&str> {
        let start = *self.line_starts.get(line.checked_sub(1)?)?;
        let end = self
            .line_starts
            .get(line)
            .copied()
            .unwrap_or(self.text.len());
        Some(self.text[start..end].trim_end_matches(['\r', '\n']))
    }

    /// Resolves a file name relative to the directory containing this source.
    ///
    /// Used for the compile-time `__FILE__` constant. Sources without a name
    /// resolve to an empty string, matching the single-file .NET behaviour.
    pub(crate) fn directory(&self) -> String {
        let Some(name) = self.name() else {
            return String::new();
        };
        std::path::Path::new(name)
            .parent()
            .map(|path| path.to_string_lossy().into_owned())
            .unwrap_or_default()
    }
}
