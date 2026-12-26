#nullable enable
using EasyCon.Core.Capabilities;
using EasyCon.Core.Hosting;
using EasyCon.Core.Scripting;
using EasyCon.Python;
using EasyCon.Tests.Support;
using EasyScript;

namespace EasyCon.Tests.Python;

/// <summary>Python 运行时集成测试：依赖本机 CPython（无 CPython 时自动 Ignore），[NonParallelizable] 避免并发争用 GIL。</summary>
[TestFixture]
[NonParallelizable]
public sealed class PythonSessionTests
{
    private string _root = "";

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        if (!PythonDllLocator.TryResolve(out _, out string? error))
        {
            Assert.Ignore($"本机未找到可用的 CPython libpython，跳过 Python 运行时集成测试：{error}");
        }
    }

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "ezcon-py-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static CapabilityLease Assemble(string? python = null, ICGamePad? pad = null, RecordingIo? io = null, CancellationToken token = default)
        => ScriptHostAssembler.Assemble(new ScriptHostContext
        {
            Console = new ConsoleIoAdapter(io ?? new RecordingIo()),
            Pad = pad,
            EnableOcr = false,
            EnableInference = false,
            CancellationToken = token,
            ScriptDirectory = python,
        });

    [Test]
    public void Run_ExecutesMathAndRoutesStdoutToHostConsole()
    {
        var io = new RecordingIo();
        using CapabilityLease lease = Assemble(io: io);
        PythonScriptRunner.Run("x = 6 * 7\nprint(f'answer={x}', 100 + 1)\n", "<smoke>",
            new PythonSessionOptions { ProjectDirectory = _root }, lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Does.Contain("answer=42 101"));
    }

    [Test]
    public void Run_PadPortProducesKeyEventsOnRecordingPad()
    {
        var pad = new RecordingPad();
        using CapabilityLease lease = Assemble(pad: pad);
        PythonScriptRunner.Run("import easycon\neasycon.pad.click_buttons(easycon.pad.A, 50)\n", "<pad>",
            new PythonSessionOptions { ProjectDirectory = _root }, lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(pad.Events, Is.Not.Empty, "RecordingPad 应收到 Python easycon.pad.click_buttons 产生的按键事件");
        Assert.That(pad.Events, Has.Some.EqualTo("KEY 3 50"));
    }

    [Test]
    public void Run_PadConstantsAreMutuallyExclusiveNumericMasks()
    {
        const string code = """
            import easycon
            names = ["A", "B", "X", "Y", "L", "R", "ZL", "ZR", "MINUS", "PLUS",
                     "LCLICK", "RCLICK", "HOME", "CAPTURE", "TOP", "TOP_RIGHT", "RIGHT",
                     "DOWN_RIGHT", "DOWN", "DOWN_LEFT", "LEFT", "TOP_LEFT", "LS", "RS"]
            values = [getattr(easycon.pad, name) for name in names]
            assert all(isinstance(v, int) and not isinstance(v, bool) and v > 0 for v in values)
            for i, a in enumerate(values):
                for b in values[i + 1:]:
                    assert (a & b) == 0, (a, b)
                    assert a + b == (a | b)
            assert easycon.pad.A + easycon.pad.B != easycon.pad.A
            print("mask-check-ok")
            """;
        var io = new RecordingIo();
        using CapabilityLease ioLease = Assemble(io: io);
        PythonScriptRunner.Run(code, "<masks>", new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
            ioLease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Does.Contain("mask-check-ok"));
    }

    [Test]
    public void Run_PadCombinedClickPressesAndReleasesMultipleKeys()
    {
        var pad = new RecordingPad();
        using CapabilityLease lease = Assemble(pad: pad);
        PythonScriptRunner.Run("import easycon\neasycon.pad.click_buttons(easycon.pad.A + easycon.pad.B, 20)\n", "<combo>",
            new PythonSessionOptions { ProjectDirectory = _root }, lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(pad.Events, Is.EqualTo(new[]
        {
            "KEYST 3 1", "KEYST 2 1", "KEYST 2 0", "KEYST 3 0",
        }));
    }

    [Test]
    public void Run_PadRejectsStringsAndInvalidMasks()
    {
        using CapabilityLease lease = Assemble(pad: new RecordingPad());
        PythonScriptException stringError = Assert.Throws<PythonScriptException>(() =>
            PythonScriptRunner.Run("import easycon\neasycon.pad.click_buttons('A', 10)\n", "<pad-str>",
                new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
                lease.Capabilities, _ => { }, CancellationToken.None))!;
        Assert.That(stringError.PythonTraceback, Does.Contain("不再接受字符串").Or.Contain("easycon.pad"));

        PythonScriptException maskError = Assert.Throws<PythonScriptException>(() =>
            PythonScriptRunner.Run("import easycon\neasycon.pad.click_buttons(4096 * 4096, 10)\n", "<pad-mask>",
                new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
                lease.Capabilities, _ => { }, CancellationToken.None))!;
        Assert.That(maskError.PythonTraceback, Does.Contain("无效的按键组合"));
    }

    [Test]
    public void Run_RemovedModulesAndPluginFunctionsAreNotExported()
    {
        var io = new RecordingIo();
        using CapabilityLease lease = Assemble(io: io);
        const string code = """
            import easycon
            for name in ("files", "env", "load_plugin", "reload_plugin", "unload_plugin", "unload_plugins"):
                assert not hasattr(easycon, name), name
                assert name not in easycon.__all__, name
            for name in ("pad", "capture", "vision", "ocr", "inference", "audio", "console", "timers"):
                assert name in easycon.__all__, name
            print("surface-ok")
            """;
        PythonScriptRunner.Run(code, "<surface>", new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
            lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Does.Contain("surface-ok"));
    }

    [Test]
    public void Run_MissingPadCapabilityRaisesCleanError()
    {
        using CapabilityLease lease = Assemble(pad: null);
        PythonScriptException ex = Assert.Throws<PythonScriptException>(() =>
            PythonScriptRunner.Run("import easycon\neasycon.pad.click_buttons(easycon.pad.A, 10)\n", "<nopad>",
                new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
                lease.Capabilities, _ => { }, CancellationToken.None))!;
        Assert.That(ex.PythonTraceback, Does.Contain("不可用"));
    }

    [Test]
    public void Run_TimersFireDuringDelayAndDrainRemainingTimers()
    {
        var io = new RecordingIo();
        using CapabilityLease lease = Assemble(io: io);
        const string code = """
            import easycon
            fired = []
            def tick(tag):
                fired.append(tag)
                print("tick:", tag)
                return False
            easycon.timers.register(tick, 0.03, "once", repeat=False)
            easycon.timers.register(lambda: print("tick: second"), 0.05, repeat=False)
            easycon.delay(0.3)
            # 脚本主体结束时不主动卸载，让 DrainTimers 处理剩余的一次性 timer
            print("after delay", fired)
            """;
        PythonScriptRunner.Run(code, "<timers>", new PythonSessionOptions { ProjectDirectory = _root },
            lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Has.Some.EqualTo("tick: once"));
        Assert.That(io.Lines, Has.Some.EqualTo("tick: second"));
        Assert.That(io.Lines, Has.Some.Contains("after delay ['once']"));
    }

    [Test]
    public void Run_QuitStopsScriptEarly()
    {
        var io = new RecordingIo();
        using CapabilityLease lease = Assemble(io: io);
        PythonScriptRunner.Run("import easycon\nprint('before')\neasycon.quit()\nprint('after')\n", "<quit>",
            new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
            lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Has.Some.EqualTo("before"));
        Assert.That(io.Lines, Has.None.EqualTo("after"));
    }

    [Test]
    public void Run_SyntaxErrorAndRuntimeErrorReportPythonScriptException()
    {
        using CapabilityLease lease = Assemble();
        PythonScriptException syntax = Assert.Throws<PythonScriptException>(() =>
            PythonScriptRunner.Run("def broken(:\n    pass\n", "broken.py",
                new PythonSessionOptions { ProjectDirectory = _root }, lease.Capabilities, _ => { }, CancellationToken.None))!;
        Assert.That(syntax.Line, Is.GreaterThanOrEqualTo(1));

        PythonScriptException runtime = Assert.Throws<PythonScriptException>(() =>
            PythonScriptRunner.Run("x = 1\nraise ValueError('custom-boom')\n", "runtime_err.py",
                new PythonSessionOptions { ProjectDirectory = _root }, lease.Capabilities, _ => { }, CancellationToken.None))!;
        Assert.Multiple(() =>
        {
            Assert.That(runtime.Message, Does.Contain("custom-boom"));
            Assert.That(runtime.PythonTraceback, Does.Contain("runtime_err.py"));
            Assert.That(runtime.Line, Is.EqualTo(2));
        });
    }

    [Test]
    public void Run_CancellationInterruptsPythonDelay()
    {
        using var cts = new CancellationTokenSource(250);
        using CapabilityLease lease = Assemble(token: cts.Token);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<OperationCanceledException>(() =>
            PythonScriptRunner.Run("import easycon\neasycon.delay(10)\n", "<cancel>",
                new PythonSessionOptions { ProjectDirectory = _root, DrainTimers = false },
                lease.Capabilities, _ => { }, cts.Token));
        Assert.That(sw.Elapsed.TotalSeconds, Is.LessThan(8));
    }

    [Test]
    public void Plugin_PreloadOptionLoadsAndSessionCleansUp()
    {
        string plugDir = Path.Combine(_root, "plugins", "sample_plug");
        Directory.CreateDirectory(plugDir);
        File.WriteAllText(Path.Combine(plugDir, "ezcon_plugin.toml"),
            "id = \"sample_plug\"\nversion = \"0.1.0\"\napi_version = \"1.0\"\nentry = \"__init__.py\"\n");
        File.WriteAllText(Path.Combine(plugDir, "__init__.py"), """
            import sys, easycon
            _tid = None

            def _ping():
                print("[sample] ping")
                return False

            def register():
                global _tid
                _tid = easycon.timers.register(_ping, 0.02, repeat=False)
                print("[sample] registered")

            def unregister():
                global _tid
                if _tid is not None:
                    easycon.timers.unregister(_tid)
                    _tid = None
                print("[sample] unregistered")
            """);

        var io = new RecordingIo();
        using CapabilityLease lease = Assemble(io: io);
        // 默认 EnablePlugins=false：项目 plugins/ 下的插件不会被自动执行
        PythonScriptRunner.Run("print('loaded ids check done')", "auto_off.py",
            new PythonSessionOptions { ProjectDirectory = _root, EnablePlugins = false },
            lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Has.None.EqualTo("[sample] registered"));

        io.Lines.Clear();
        const string code = """
            import sys, easycon
            assert any(m.startswith("_ezcon_plugin_sample_plug") for m in sys.modules)
            assert not hasattr(easycon, "load_plugin")
            easycon.delay(0.15)
            assert not easycon.timers._has_active()
            print("plugin flow done")
            """;
        PythonScriptRunner.Run(code, "plug_test.py",
            new PythonSessionOptions
            {
                ProjectDirectory = _root,
                EnablePlugins = false,
                PreloadPlugins = [plugDir],
                DrainTimers = false,
            },
            lease.Capabilities, _ => { }, CancellationToken.None);

        Assert.That(io.Lines.Count(l => l == "[sample] registered"), Is.EqualTo(1));
        Assert.That(io.Lines.Count(l => l == "[sample] unregistered"), Is.EqualTo(1));
        Assert.That(io.Lines, Does.Contain("[sample] ping"));
        Assert.That(io.Lines, Does.Contain("plugin flow done"));
        Assert.That(io.Lines, Does.Contain("[plugin] unloaded sample_plug"));
    }

    [Test]
    public void Plugin_EnablePluginsAutoLoadsProjectPlugins()
    {
        string plugDir = Path.Combine(_root, "plugins", "auto_plug");
        Directory.CreateDirectory(plugDir);
        File.WriteAllText(Path.Combine(plugDir, "ezcon_plugin.toml"), "id = \"auto_plug\"\n");
        File.WriteAllText(Path.Combine(plugDir, "__init__.py"),
            "import easycon\ndef register():\n    print('[auto_plug] loaded')\n");

        var io = new RecordingIo();
        using CapabilityLease lease = Assemble(io: io);
        PythonScriptRunner.Run("pass", "auto_on.py",
            new PythonSessionOptions { ProjectDirectory = _root, EnablePlugins = true, DrainTimers = false },
            lease.Capabilities, _ => { }, CancellationToken.None);
        Assert.That(io.Lines, Does.Contain("[auto_plug] loaded"));
    }

    [Test]
    public void ConsecutiveSessions_KeepIsolatedGlobalsArgvAndConsoleState()
    {
        using CapabilityLease lease = Assemble();
        var io1 = new RecordingIo();
        using (CapabilityLease lease1 = Assemble(io: io1))
        {
            PythonScriptRunner.Run("marker = 999\nimport sys\nprint('first-run', sys.argv[-1])\n", "first.py",
                new PythonSessionOptions { ProjectDirectory = _root, Arguments = ["A1"], DrainTimers = false },
                lease1.Capabilities, _ => { }, CancellationToken.None);
        }

        var io2 = new RecordingIo();
        using (CapabilityLease lease2 = Assemble(io: io2))
        {
            PythonScriptRunner.Run("import sys\nassert 'marker' not in globals(), 'globals leaked across sessions'\nprint('second-run', sys.argv[-1])\n",
                "second.py", new PythonSessionOptions { ProjectDirectory = _root, Arguments = ["B2"], DrainTimers = false },
                lease2.Capabilities, _ => { }, CancellationToken.None);
        }
        Assert.That(io1.Lines, Does.Contain("first-run A1"));
        Assert.That(io2.Lines, Does.Contain("second-run B2"));
        _ = lease;
    }

    [Test]
    public void GeneratedStubs_AreValidPythonSyntax()
    {
        PythonRuntime.EnsureInitialized();
        using var engine = new PythonEngine();
        using IPythonSession session = engine.CreateSession(new PythonSessionOptions(), new Dictionary<string, object?>(), CancellationToken.None);
        // 借内置 compile() 校验 .pyi 语法合法性
        string check = string.Join("\n", new[]
        {
            "src = '''" + PythonStubGenerator.GenerateMainStub().Replace("\\", "\\\\") + "'''",
            "compile(src, 'easycon/__init__.pyi', 'exec')",
            "print('stub syntax ok')",
        });
        session.Execute(check, "<pyi-check>");
        Assert.Pass("生成的 .pyi 可被 CPython compile() 解析");
    }
}