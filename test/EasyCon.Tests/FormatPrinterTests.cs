using EasyCon.Script;
using EasyCon.Script.Syntax;

namespace EasyCon.Tests;

[TestFixture]
public class FormatPrinterTests
{
    [Test]
    public void Format_DefaultsAndCalls_RoundTrip()
    {
        const string source = """
            FUNC show($a: INT = -1, $b: DOUBLE = 1.0, $s: STRING = "a&b", $flag: BOOL = false)
                PRINT $s
            ENDFUNC
            CALL show
            show 2, 0.5, "end", true
            """;
        string formatted = Format(source);
        Assert.That(formatted, Is.EqualTo(Normalize(source)));
        Assert.That(Format(formatted), Is.EqualTo(formatted));
        Assert.That(Compilation.CompileSource(formatted).Image, Is.Not.Null);
    }

    [Test]
    public void Format_IfElifElse_IndentsBranchBodies()
    {
        var code = """
IF $x == 1
A
ELIF $x == 2
B
ELSE
PRINT OK
ENDIF
""";

        var expected = """
IF $x == 1
    A
ELIF $x == 2
    B
ELSE
    PRINT OK
ENDIF
""";

        Assert.That(Format(code), Is.EqualTo(Normalize(expected)));
    }

    [Test]
    public void Format_VariableFor_IndentsBranchBodies()
    {
        var code = """
IF @你好>95
ENDIF
for $i = 0 to 5
next
""";

        var expected = """
IF @你好 > 95
ENDIF
FOR $i = 0 TO 5
NEXT
""";

        Assert.That(Format(code), Is.EqualTo(Normalize(expected)));
    }

    [Test]
    public void Format_StringLiteral_RoundTrips()
    {
        var code = "$s = \"hello\"";
        Assert.That(Format(code), Is.EqualTo("$s = \"hello\""));
    }

    [Test]
    public void Format_StringWithEscape_RoundTrips()
    {
        var code = "$s = \"hello\\nworld\"";
        Assert.That(Format(code), Is.EqualTo("$s = \"hello\\nworld\""));
    }

    [Test]
    public void Format_StringWithEscapedQuote_RoundTrips()
    {
        var code = "$s = \"say \\\"hi\\\" here\"";
        Assert.That(Format(code), Is.EqualTo("$s = \"say \\\"hi\\\" here\""));
    }

    private static string Format(string code)
    {
        return Normalize(Compilation.FormatSource(code));
    }

    private static string Normalize(string text) =>
        text.Replace("\r\n", "\n").Trim();
}