//! Runtime values for the ECS TreeWalk interpreter.
//!
//! M0 covers scalars (integer / string / boolean); M1 adds arrays; M2 adds
//! wide values (DOUBLE) and structs. Unsupported shapes fail loudly rather
//! than silently coercing.

/// A runtime value.
#[derive(Clone, Debug, PartialEq)]
pub enum Value {
    /// 32-bit signed integer (ECS `INT`).
    Int(i32),
    /// 64-bit floating point (ECS `DOUBLE`).
    Double(f64),
    /// String content (quotes already stripped).
    Str(String),
    /// Boolean.
    Bool(bool),
    /// Homogeneous array (`[a, b, c]`).
    Array(Vec<Value>),
    /// Struct instance; fields in declaration order.
    Struct {
        /// Struct type name.
        name: String,
        /// Field name → value, in declaration order.
        fields: Vec<(String, Value)>,
    },
    /// No value (`VOID`).
    Void,
}

impl Value {
    /// ECS truthiness: an integer is true when non-zero (S contract).
    pub fn truthy(&self) -> bool {
        match self {
            Value::Int(n) => *n != 0,
            Value::Double(f) => *f != 0.0,
            Value::Bool(b) => *b,
            Value::Str(s) => !s.is_empty(),
            Value::Array(items) => !items.is_empty(),
            Value::Struct { .. } => true,
            Value::Void => false,
        }
    }

    /// `TOSTR` as used by `PRINT` (top-level context, S-07).
    pub fn to_display(&self) -> String {
        match self {
            Value::Array(_) | Value::Struct { .. } => self.to_display_nested(),
            Value::Void => String::new(),
            other => other.to_display_scalar(),
        }
    }

    /// `TOSTR` nested context (array elements, S-08): `VOID` renders as `void`.
    pub fn to_display_nested(&self) -> String {
        match self {
            Value::Array(items) => {
                let parts: Vec<String> = items.iter().map(Value::to_display_nested).collect();
                format!("[{}]", parts.join(", "))
            }
            Value::Struct { name, .. } => format!("struct:{name}"),
            Value::Void => "void".to_owned(),
            other => other.to_display_scalar(),
        }
    }

    fn to_display_scalar(&self) -> String {
        match self {
            Value::Int(n) => n.to_string(),
            Value::Double(f) => format_double(*f),
            Value::Str(s) => s.clone(),
            Value::Bool(b) => b.to_string(),
            // Arrays/structs/void are handled by the callers above.
            Value::Array(_) | Value::Struct { .. } | Value::Void => String::new(),
        }
    }

    /// Coerce to an integer for durations / loop bounds / indices.
    pub fn as_int(&self) -> Option<i32> {
        match self {
            Value::Int(n) => Some(*n),
            Value::Bool(b) => Some(i32::from(*b)),
            Value::Double(f) => Some(*f as i32),
            _ => None,
        }
    }

    /// Coerce to a float for mixed numeric arithmetic.
    pub fn as_float(&self) -> Option<f64> {
        match self {
            Value::Int(n) => Some(*n as f64),
            Value::Double(f) => Some(*f),
            Value::Bool(b) => Some(if *b { 1.0 } else { 0.0 }),
            _ => None,
        }
    }

    /// Reads a struct field by name.
    pub fn field(&self, name: &str) -> Option<&Value> {
        match self {
            Value::Struct { fields, .. } => fields.iter().find(|(n, _)| n == name).map(|(_, v)| v),
            _ => None,
        }
    }
}

/// Formats a DOUBLE like .NET `F64.ToString()` for the corpus value range:
/// integral values drop the fractional part (`3000.0` → `3000`), others keep
/// the shortest round-trip decimal (`1.5` → `1.5`).
fn format_double(f: f64) -> String {
    if f.is_finite() && f.fract() == 0.0 && f.abs() < 1e15 {
        format!("{}", f as i64)
    } else {
        format!("{f}")
    }
}

/// Strips a single pair of matching double quotes, if present.
pub fn strip_quotes(s: &str) -> String {
    let bytes = s.as_bytes();
    if bytes.len() >= 2
        && (bytes[0] == b'"' || bytes[0] == b'\'')
        && bytes[0] == bytes[bytes.len() - 1]
    {
        s[1..s.len() - 1].to_owned()
    } else {
        s.to_owned()
    }
}
