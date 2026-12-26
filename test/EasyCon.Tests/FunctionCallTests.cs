using EasyCon.Script;
using EasyCon.Script.Binding;
using EasyCon.Script.Bytecode;
using EasyCon.Tests.Support;

namespace EasyCon.Tests;

[TestFixture]
public class FunctionCallTests
{
    private static EcxHost Run(string source, bool optimize = true)
    {
        CompileResult result = Compilation.CompileSource(source, new CompileOptions { Optimize = optimize, UseDiskCache = false });
        Assert.That(result.Image, Is.Not.Null, string.Join("\n", result.Diagnostics));
        EcxHost host = EcsTestHost.CreateRecording();
        host.Rand = _ => throw new AssertionException("输出文本不应调用 RAND");
        Assert.That(EcxInterpreter.Run(result.Image!, host), Is.Zero);
        return host;
    }

    [TestCase("PRINT")]
    [TestCase("alert")]
    public void Output_SubstitutesOnlyWholeReferences(string command)
    {
        EcxHost host = Run($"""
            _N = 7
            $v = 12
            {command} RAND()
            {command} 你好！已刷 & $v & 次
            {command} $v & _N
            {command} $v + 1 & / & $v[0] & / & _N * 3
            {command} 001 + 2 & / & missing($v)
            {command} "$v" & " & " & _N
            {command} ($v)
            """);
        Assert.That(command == "PRINT" ? host.Lines : host.Alerts, Is.EqualTo(new[]
        {
            "RAND()", "你好！已刷12次", "127", "$v + 1/$v[0]/_N * 3", "001 + 2/missing($v)", "$v & 7", "($v)",
        }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Statements_AcceptNestedExpressionsAndDefaults(bool optimize)
    {
        EcxHost host = Run("""
            FUNC tone($hz:INT, $ms:INT = 25)
                beep $hz, $ms
            ENDFUNC
            FUNC twice($n:INT = 3):INT
                RETURN $n * 2
            ENDFUNC
            tone 400 + 40
            tone 440, twice(5)
            BEEP (400 + 40), 15
            WAIT twice()
            WAIT twice(4) + 1
            WAIT
            REBOOT
            """, optimize);
        Assert.That(host.BeepLog, Is.EqualTo(new[] { "BEEP 440 25", "BEEP 440 10", "BEEP 440 15" }));
        Assert.That(host.WaitLog, Is.EqualTo(new[] { "WAIT 6", "WAIT 9", "WAIT 50" }));
    }

    [Test]
    [SetCulture("de-DE")]
    public void DecimalDefaults_UseSourceSyntaxRegardlessOfLocale()
    {
        EcxHost host = Run("""
            FUNC scaled($ratio:DOUBLE = 1.25):INT
                RETURN INT($ratio * 100)
            ENDFUNC
            $result = scaled()
            PRINT $result
            """);
        Assert.That(host.Lines, Is.EqualTo(new[] { "125" }));
    }

    [Test]
    public void Defaults_PreserveLiteralTypesAndEscapes()
    {
        EcxHost host = Run("""
            CALL show
            show 0, "", false, 2.5
            show 1, "explicit"
            FUNC show($n = -3, $s:STRING = "a\tb", $flag:BOOL = true, $ratio:DOUBLE = -1.5)
                PRINT $n & ":" & $s & ":" & $flag & ":" & $ratio
            ENDFUNC
            """);
        Assert.That(host.Lines, Is.EqualTo(new[] { "-3:a\tb:true:-1.5", "0::false:2.5", "1:explicit:true:-1.5" }));
    }

    [Test]
    public void Overload_PrefersFewerOmittedArguments()
    {
        EcxHost host = Run("""
            FUNC selectValue($n:INT, $bonus:INT = 3):INT
                RETURN $n + $bonus
            ENDFUNC
            FUNC selectValue($n:INT):INT
                RETURN $n
            ENDFUNC
            $first = selectValue(10)
            $second = selectValue(10, 5)
            PRINT $first & ":" & $second
            """);
        Assert.That(host.Lines, Is.EqualTo(new[] { "10:15" }));
    }

    [TestCase("$x:INT = 2, $y:INT")]
    [TestCase("$x:INT = RAND()")]
    [TestCase("$x:INT = __TIME__")]
    [TestCase("$x:INT = 1 + 2")]
    [TestCase("$x:INT, $y:INT = $x")]
    [TestCase("$x:INT = \"1\"")]
    [TestCase("$x:BOOL = 1")]
    [TestCase("$x:INT[] = [1,2]")]
    public void InvalidDefault_ReportsDeclarationError(string parameters)
    {
        CompileResult result = Compilation.CompileSource($"FUNC invalid({parameters})\nENDFUNC");
        Assert.That(result.Image, Is.Null);
        Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.InvalidDefault), string.Join("\n", result.Diagnostics));
    }

    [Test]
    public void ExternFunction_RejectsDefaultParameter()
    {
        CompileResult result = Compilation.CompileSource("""
            EXTERN FUNC native($x:INT = 1) FROM "libnative"
            """);
        Assert.That(result.Image, Is.Null);
        Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.InvalidDefault));
    }

    [Test]
    public void EquallySpecificDefaults_ReportAmbiguity()
    {
        CompileResult result = Compilation.CompileSource("""
            FUNC choose($x:INT = 1)
            ENDFUNC
            FUNC choose($x:STRING = "text")
            ENDFUNC
            CALL choose
            """);
        Assert.That(result.Image, Is.Null);
        Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.AmbiguousCall));
    }

    [Test]
    public void Output_RuntimeValuesAndQuotedReferences()
    {
        EcxHost host = Run("""
            $x = 3
            PRINT __TIME__ & " / " & "$x"
            ALERT $x & " / " & __TIME__
            PRINT $unbound + 2
            """);
        Assert.That(host.Lines, Is.EqualTo(new[] { "0 / $x", "$unbound + 2" }));
        Assert.That(host.Alerts, Is.EqualTo(new[] { "3 / 0" }));
    }

    [TestCase("BEEP(440, 100)")]
    [TestCase("WAIT(50)")]
    [TestCase("WAIT (50)")]
    [TestCase("REBOOT()")]
    [TestCase("RAND()")]
    [TestCase("show(1)")]
    [TestCase("math.show(1, 2)")]
    public void ParenthesizedCallStatement_HasDedicatedDiagnostic(string source)
    {
        CompileResult result = Compilation.CompileSource(source);
        Assert.That(result.Image, Is.Null);
        Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.ParenthesizedStatement));
    }

    [TestCase("$x = RAND(1,)")]
    [TestCase("$x = RAND(1")]
    [TestCase("$x = RAND(, 1)")]
    [TestCase("BEEP(440,)")]
    [TestCase("BEEP(440, 10")]
    [TestCase("BEEP(, 10)")]
    [TestCase("WAIT(1, 2)")]
    [TestCase("WAIT 1, 2")]
    [TestCase("FUNC bad($x:INT = )\nENDFUNC")]
    [TestCase("FUNC bad($x:INT = 1,)\nENDFUNC")]
    [TestCase("FUNC bad($x:INT, $y:INT = 1)\nENDFUNC\nCALL bad")]
    [TestCase("FUNC bad($x:INT = 3\nENDFUNC")]
    public void InvalidSyntaxOrArity_ProducesNoImage(string source)
    {
        CompileResult result = Compilation.CompileSource(source);
        Assert.That(result.Image, Is.Null);
        Assert.That(result.Diagnostics.Any(d => d.IsError), Is.True);
    }

    [Test]
    public void Manifest_DeterminesVisibilityAndSyscallIds()
    {
        var fields = typeof(BuiltinFunctions).GetFields().Where(f => f.FieldType == typeof(EasyCon.Script.Symbols.FunctionSymbol));
        Assert.That(BuiltinFunctions.Manifest.Where(item => !item.IsRuntimeValue).Select(item => item.Symbol),
            Is.EquivalentTo(fields.Select(field => field.GetValue(null))));
        foreach (var item in BuiltinFunctions.Manifest)
        {
            Assert.That(BuiltinFunctions.GetAll().Contains(item.Symbol), Is.EqualTo(item.InRootScope), item.Symbol.Name);
            Assert.That(BuiltinFunctions.GetLibOnlyHoles().Contains(item.Symbol), Is.EqualTo(item.LibraryOnly), item.Symbol.Name);
            bool syscall = item.Route == BuiltinFunctions.BuiltinRoute.Syscall;
            Assert.That(EcsSyscall.TryGetId(item.Symbol.Name, out int id), Is.EqualTo(syscall), item.Symbol.Name);
            Assert.That(id, Is.EqualTo(item.SyscallId));
            if (syscall) Assert.That(EcsSyscall.Names[id], Is.EqualTo(item.Symbol.Name));
        }
    }
}