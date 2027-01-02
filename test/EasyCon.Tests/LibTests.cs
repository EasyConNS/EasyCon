using EasyCon.Core.Runner;
using EasyCon.Script;
using EasyCon.Script.Ssa;
using EasyCon.Script.Symbols;
using EasyCon.Script.Syntax;
using EasyCon.Tests.Support;
using EasyScript;
using System.Collections.Immutable;

namespace EasyCon.Tests;

/// <summary>
/// 测试 lib 导入语义（docs/ModuleImportRules.md：R1 同目录互见、
/// R2 导入基准 = 项目 lib/ 目录（只允许相对路径）、R3 main 隐式导入 lib/（重复显式导入忽略）、
/// R4 lib/ 子目录必须显式导入）、隔离绑定、解析限制。
/// </summary>
[TestFixture]
public class LibTests
{
    private string _tempDir = null!;
    private string _libDir = null!;

    [SetUp]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"EasyConTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _libDir = Path.Combine(_tempDir, "lib");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private string WriteMain(string code)
    {
        var path = Path.Combine(_tempDir, "main.ecs");
        File.WriteAllText(path, code);
        return path;
    }

    private string WriteLib(string fileName, string code)
    {
        var path = Path.Combine(_libDir, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, code);
        return path;
    }

    private string WriteOuter(string fileName, string code)
    {
        // lib/ 之外的目录：不自动导入，也不可显式导入（R2/R4）
        var path = Path.Combine(_tempDir, "other", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, code);
        return path;
    }

    private static Value EvalResult(CompileResult compileResult)
    {
        if (compileResult.Image == null)
            throw new Exception($"编译错误: {string.Join("; ", compileResult.Diagnostics.Where(d => d.IsError).Select(d => d.Message))}");
        return SsaVm.Run(compileResult, EcsTestHost.Capabilities(new RecordingIo()),
            new CancellationTokenSource().Token, []);
    }

    private static (CompileResult Result, bool Success, List<string> Errors) CompileFile(string filePath)
    {
        var result = Compilation.CompileFile(filePath, new CompileOptions { });
        var errors = result.Diagnostics.Where(d => d.IsError).Select(d => d.Message).ToList();
        return (result, errors.Count == 0, errors);
    }

    private static (Value Result, bool Success, List<string> Errors) RunFile(
        string filePath,
        ImmutableDictionary<string, Func<int>>? extGetters = null)
    {
        var (result, success, errors) = CompileFile(filePath);
        if (!success)
            return (Value.Void, false, errors);
        return (EvalResult(result), true, []);
    }

    #region 自动导入（R3：main 隐式导入 lib/）

    [Test]
    public void Module_OuterDir_NotVisible()
    {
        // R4：lib/ 之外且未显式导入的模块不可见（lib/ 经 R3 自动导入，外部目录验证 R4）
        WriteOuter("math.ecs", @"
FUNC double($x) : int
    RETURN $x * 2
ENDFUNC
");
        var mainPath = WriteMain("$r = double(21)");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False, "未导入的外部目录模块应不可见");
        Assert.That(errors, Has.Some.Contains("找不到"));
    }

    [Test]
    public void AutoLoad_MultipleLibFiles()
    {
        // R3：main 隐式导入 lib/ 全部模块——无需 IMPORT 即可调用
        WriteLib("a.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        WriteLib("b.ecs", @"
FUNC mul($a, $b) : int
    RETURN $a * $b
ENDFUNC
");
        var mainPath = WriteMain("$r = add(mul(3, 4), 5)");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
    }

    [Test]
    public void AutoLoad_NoLibDir_Succeeds()
    {
        // 不创建 lib 目录
        var mainPath = WriteMain("$x = 42");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
    }

    [Test]
    public void AutoLoad_EmptyLibDir_Succeeds()
    {
        Directory.CreateDirectory(_libDir);
        var mainPath = WriteMain("$x = 42");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
    }

    #endregion

    #region 库模块顶层语句（模块语义：lib 顶层语句合法化为 &lt;init:module&gt;）

    [Test]
    public void LibParse_ConstantDef_Succeeds()
    {
        WriteLib("const.ecs", "_MAX = 100");
        var mainPath = WriteMain("$x = 1");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
    }

    [Test]
    public void LibParse_FuncDef_Succeeds()
    {
        WriteLib("func.ecs", @"
FUNC greet : int
    RETURN 42
ENDFUNC
");
        var mainPath = WriteMain("$x = greet()");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
    }

    [Test]
    public void LibInit_TopLevelStatements_BecomeInit()
    {
        // 模块语义（ModuleSystem.md §6）：lib 顶层语句进入 &lt;init:module&gt;，链接序先于 main 执行
        WriteLib("init.ecs", "$cnt = 0\n$cnt = $cnt + 1\n");
        var mainPath = WriteMain("$x = 1\nRETURN $x");
        var (result, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        var init = result.Artifacts.Single(a => a.Name == "lib/init");
        Assert.That(init.HasInit, Is.True, "顶层语句应置 HasInit（&lt;init:module&gt;）");
    }

    [Test]
    public void LibInit_WaitAndKeyStatements_Compile()
    {
        WriteLib("init.ecs", "WAIT 1\nA 1\n");
        var mainPath = WriteMain("$x = 1\nRETURN $x");
        var (result, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(result.Image!.KeyAction, Is.True, "lib init 的按键应并集进 KeyAction");
    }

    #endregion

    #region 作用域隔离 - lib 不能访问主脚本变量

    [Test]
    public void LibScope_CannotAccessMainGlobal()
    {
        WriteLib("bad.ecs", @"
FUNC leak : int
    RETURN $mainVar
ENDFUNC
");
        var mainPath = WriteMain(@"$mainVar = 42
$r = leak()
");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False, "lib function should not access main script variable");
        Assert.That(errors, Has.Some.Contains("找不到变量"));
    }

    [Test]
    public void LibScope_CannotAccessMainConstant()
    {
        WriteLib("bad.ecs", @"
FUNC leak : int
    RETURN _MAIN_CONST
ENDFUNC
");
        var mainPath = WriteMain(@"_MAIN_CONST = 99
$r = leak()
");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False, "lib function should not access main script constant");
        Assert.That(errors, Has.Some.Contains("找不到变量"));
    }

    #endregion

    #region 作用域隔离 - lib 可以访问自身常量

    [Test]
    public void LibScope_CanAccessLibOwnConstant()
    {
        WriteLib("lib1.ecs", @"
_offset = 10
FUNC addOffset($x) : int
    RETURN $x + _offset
ENDFUNC
");
        var mainPath = WriteMain("$r = addOffset(5)\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(15));
    }

    #endregion

    [Test]
    public void LibScope_LibFuncCanCallOtherLibFunc()
    {
        WriteLib("lib1.ecs", @"
FUNC square($x) : int
    RETURN $x * $x
ENDFUNC
FUNC sumSquares($a, $b) : int
    RETURN square($a) + square($b)
ENDFUNC
");
        var mainPath = WriteMain("$r = sumSquares(3, 4)\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(25));
    }

    [Test]
    public void LibScope_MultipleLibFiles_CrossRef()
    {
        // 导入规则 R1：同目录互见——lib 内模块互调无需 IMPORT（b 直接调用 a 的 double）
        WriteLib("a.ecs", @"
FUNC double($x) : int
    RETURN $x * 2
ENDFUNC
");
        WriteLib("b.ecs", @"
FUNC quad($x) : int
    RETURN double(double($x))
ENDFUNC
");
        var mainPath = WriteMain("$r = quad(3)\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(12));
    }

    #region 主脚本调用 lib 函数

    [Test]
    public void MainCanCall_LibFunction()
    {
        WriteLib("math.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        var mainPath = WriteMain("$r = add(10, 20)\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(30));
    }

    [Test]
    public void MainCanCall_LibFunctionRecursive()
    {
        WriteLib("math.ecs", @"
FUNC fib($n) : int
    IF $n <= 1
        RETURN $n
    ENDIF
    RETURN fib($n - 1) + fib($n - 2)
ENDFUNC
");
        var mainPath = WriteMain("$r = fib(10)\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(55));
    }

    [Test]
    public void LibGlobal_NotAccessibleFromMain()
    {
        // main 引用 lib 全局变量 → 编译错误（变量不可见）
        WriteLib("lib1.ecs", "_data = 42");
        var mainPath = WriteMain("$r = _data");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False);
        Assert.That(errors, Has.Some.Contains("找不到变量"));
    }

    [Test]
    public void LibGlobal_SameNameMainGlobal_NoConflict()
    {
        // main 声明与 lib 同名全局变量 → 不冲突（lib 变量不暴露）
        WriteLib("lib1.ecs", "_offset = 10");
        var mainPath = WriteMain("_offset = 20\nRETURN _offset");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(20));
    }

    [Test]
    public void LibGlobal_LibFuncCanAccessOwnGlobal()
    {
        // lib 函数访问 lib 自身全局变量（回归）
        WriteLib("lib1.ecs", @"
_offset = 10
FUNC addOffset($x) : int
    RETURN $x + _offset
ENDFUNC
");
        var mainPath = WriteMain("$r = addOffset(5)\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(15));
    }

    [Test]
    public void LibGlobal_MainFuncLocalCanShadowName()
    {
        // main 函数内声明与 lib 全局同名的局部变量 → 允许
        WriteLib("lib1.ecs", @"
_data = 99
FUNC getLibData() : int
    RETURN _data
ENDFUNC
");
        var mainPath = WriteMain(@"FUNC mainFunc() : int
    $data = 1
    RETURN $data
ENDFUNC
$r = mainFunc()
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(1));
    }

    [Test]
    public void LibGlobal_VarIsolation()
    {
        // lib 中 $counter 是可变全局变量，lib 函数可读写，main 不可见
        WriteLib("lib1.ecs", @"
$counter = 0
FUNC increment() : int
    $counter = $counter + 1
    RETURN $counter
ENDFUNC
FUNC getCounter() : int
    RETURN $counter
ENDFUNC
");
        var mainPath = WriteMain(@"$r = increment()
$r = increment()
$r = getCounter()
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(2));
    }

    [Test]
    public void LibGlobal_VarNoConflictWithMain()
    {
        // main 声明与 lib 同名 $ 全局变量 → 不冲突（lib 变量不暴露）
        WriteLib("lib1.ecs", "$total = 0");
        var mainPath = WriteMain("$total = 10\nRETURN $total");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(10));
    }

    [Test]
    public void LibGlobal_VarNotAccessibleFromMain()
    {
        // main 引用 lib $ 全局变量 → 编译错误（变量不可见）
        WriteLib("lib1.ecs", "$count = 5");
        var mainPath = WriteMain("$r = $count");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False);
        Assert.That(errors, Has.Some.Contains("找不到变量"));
    }

    [Test]
    public void LibGlobal_VarInit_ArbitraryExpressions()
    {
        // 模块语义：lib 顶层赋值是 &lt;init&gt; 语句，非常量表达式合法（运行期求值）
        WriteLib("lib1.ecs", "$val = 1 + 2\nFUNC get() : int\n RETURN $val\nENDFUNC");
        var mainPath = WriteMain("RETURN get()");
        var (result, success, errors) = CompileFile(mainPath);
        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(EvalResult(result).AsInt(), Is.EqualTo(3));
    }

    [Test]
    public void LibGlobal_VarNonConstantInit_RunsAtInit()
    {
        WriteLib("lib1.ecs", "$v = RAND(10)\nFUNC get() : int\n RETURN $v\nENDFUNC");
        var mainPath = WriteMain("RETURN get()");
        var (result, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(EvalResult(result).AsInt(), Is.InRange(0, 9));
    }

    #endregion

    #region lib 函数可调用内置函数

    [Test]
    public void LibScope_CanCallBuiltin()
    {
        WriteLib("lib1.ecs", @"
FUNC myRand : int
    RETURN RAND(100)
ENDFUNC
");
        var mainPath = WriteMain("$r = myRand()\nRETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.InRange(0, 99));
    }

    #endregion

    #region import 语句显式导入（R2：相对 lib/；R4：子目录必须显式导入）

    [Test]
    public void Import_LoadsLibSubdirFile()
    {
        // R4：显式导入 lib/ 子目录模块（路径相对 lib/ 解析）
        WriteLib("sub/math.ecs", @"
FUNC triple($x) : int
    RETURN $x * 3
ENDFUNC
");
        var mainPath = WriteMain(@"IMPORT ""sub/math.ecs""
$r = triple(7)
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(21));
    }

    [Test]
    public void Import_MultipleImports()
    {
        WriteLib("sub/a.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        WriteLib("sub/b.ecs", @"
FUNC mul($a, $b) : int
    RETURN $a * $b
ENDFUNC
");
        var mainPath = WriteMain(@"IMPORT ""sub/a.ecs""
IMPORT ""sub/b.ecs""
$r = add(mul(3, 4), 5)
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));

        var result = EvalResult(compilation);
        Assert.That(result.AsInt(), Is.EqualTo(17));
    }

    [Test]
    public void Import_DuplicateAutoImport_Ignored()
    {
        // R3 重复导入：lib/ 顶层已自动导入，显式 IMPORT 同名模块直接忽略（不报错、不重复编译）
        WriteLib("math.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        var mainPath = WriteMain(@"IMPORT ""math.ecs""
IMPORT ""math.ecs""
$r = add(10, 20)
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(compilation.Artifacts.Count(a => a.Name == "lib/math"), Is.EqualTo(1));
        Assert.That(EvalResult(compilation).AsInt(), Is.EqualTo(30));
    }

    [Test]
    public void Import_DuplicateAutoImport_AliasTakesPrecedence()
    {
        // 重复导入以显式导入为准：有 AS → 按别名限定访问（覆盖隐式导入的全局可见）
        WriteLib("math.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        var mainPath = WriteMain(@"IMPORT ""math.ecs"" AS m
$r = m.add(10, 20)
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(EvalResult(compilation).AsInt(), Is.EqualTo(30));

        // 无限定名不可达：显式 AS 名字取代隐式导入的全局注入
        WriteMain(@"IMPORT ""math.ecs"" AS m
$r = add(10, 20)
RETURN $r");
        var (_, unqualifiedSuccess, unqualifiedErrors) = CompileFile(mainPath);
        Assert.That(unqualifiedSuccess, Is.False, "有 AS 的重复导入应以别名为准，无限定名不可达");
        Assert.That(unqualifiedErrors, Has.Some.Contains("add"));
    }

    [Test]
    public void Import_DuplicateAutoImport_WithoutAlias_SameAsImplicit()
    {
        // 重复导入无 AS → 与隐式导入没有区别（全局可见）
        WriteLib("math.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        var mainPath = WriteMain(@"IMPORT ""math.ecs""
$r = add(10, 20)
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(EvalResult(compilation).AsInt(), Is.EqualTo(30));
    }

    [Test]
    public void Import_AbsolutePath_Rejected()
    {
        // R2：IMPORT 必须是相对路径
        var abs = Path.Combine(_libDir, "math.ecs").Replace('\\', '/');
        var mainPath = WriteMain($"IMPORT \"{abs}\"\n$x = 1\n");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False);
        Assert.That(errors, Has.Some.Contains("相对路径"));
    }

    [Test]
    public void Import_OutsideLib_Rejected()
    {
        // R2：逃出 lib/ 的相对路径（../）不可导入
        WriteOuter("math.ecs", "FUNC triple($x) : int\n    RETURN $x * 3\nENDFUNC\n");
        var mainPath = WriteMain("IMPORT \"../other/math.ecs\"\n$x = 1\n");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False);
        Assert.That(errors, Has.Some.Contains("lib/"));
    }

    [Test]
    public void Import_LibSubdirNotAutoImported()
    {
        // R3 不传递：lib/ 子目录模块未显式导入 → 不可见
        WriteLib("sub/math.ecs", @"
FUNC triple($x) : int
    RETURN $x * 3
ENDFUNC
");
        var mainPath = WriteMain("$r = triple(7)");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False);
        Assert.That(errors, Has.Some.Contains("找不到"));
    }

    [Test]
    public void Import_LibModuleImportsTopLevelLib()
    {
        // lib/ 子目录模块显式导入 lib/ 顶层模块（路径相对 lib/；R3 不传递到子目录模块）
        WriteLib("math.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        WriteLib("sub/wrap.ecs", @"
IMPORT ""math.ecs""
FUNC addTen($x) : int
    RETURN add($x, 10)
ENDFUNC
");
        var mainPath = WriteMain(@"IMPORT ""sub/wrap.ecs""
$r = addTen(5)
RETURN $r");
        var (compilation, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.True, string.Join("; ", errors));
        Assert.That(EvalResult(compilation).AsInt(), Is.EqualTo(15));
    }

    [Test]
    public void Import_UnimportedLib_NotVisible()
    {
        // R3+R4：lib/ 的 a 自动可见；外部目录的 b 未显式导入 → mul 不可见
        WriteLib("a.ecs", @"
FUNC add($a, $b) : int
    RETURN $a + $b
ENDFUNC
");
        WriteOuter("b.ecs", @"
FUNC mul($a, $b) : int
    RETURN $a * $b
ENDFUNC
");
        var mainPath = WriteMain(@"$r = add(mul(3, 4), 1)
RETURN $r");
        var (_, success, errors) = CompileFile(mainPath);

        Assert.That(success, Is.False, "未导入的外部模块 mul 应不可见");
        Assert.That(errors, Has.Some.Contains("找不到"));
    }

    #endregion
}