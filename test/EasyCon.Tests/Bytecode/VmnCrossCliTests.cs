using System.Diagnostics;
using System.Text;

namespace EasyCon.Tests.Bytecode;

/// <summary>
/// 两侧真实 CLI（.NET ezcon compile 与 nextgen Rust ezcon compile）对同一反编译源码
/// 生成的 VMN1 文件逐字节一致性对拍。测试源码由同级目录 psc_decompiler 反编译 .scs 得到。
/// </summary>
[TestFixture]
public sealed class VmnCrossCliTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(
        TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", ".."));

    private static string PscDecompilerDir => Path.GetFullPath(Path.Combine(RepoRoot, "..", "psc_decompiler"));

    private static int RunExit(string exe, string args, string workingDir, out string stdout, out string stderr)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            }
        };
        process.Start();
        Task<string> outTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new AssertionException($"进程超时: {exe} {args}");
        }
        stdout = outTask.GetAwaiter().GetResult();
        stderr = errTask.GetAwaiter().GetResult();
        return process.ExitCode;
    }

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string FindDotnetExe()
    {
        string? fromPath = Environment.GetEnvironmentVariable("PATH")?
            .Split(Path.PathSeparator)
            .Select(p => Path.Combine(p.Trim(), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
            .FirstOrDefault(File.Exists);
        return fromPath ?? "dotnet";
    }

    private static string EnsureRustEzcon()
    {
        string target = Path.Combine(RepoRoot, "nextgen", "target");
        string name = OperatingSystem.IsWindows() ? "ezcon.exe" : "ezcon";
        foreach (string rel in new[] { Path.Combine("debug", name), Path.Combine("release", name) })
        {
            string p = Path.Combine(target, rel);
            if (File.Exists(p))
                return p;
        }
        string expected = Path.Combine(target, "debug", name);
        RunExit("cargo", $"build --manifest-path {Quote(Path.Combine(RepoRoot, "nextgen", "Cargo.toml"))} -p easycon-cli", RepoRoot, out _, out string err);
        Assert.That(File.Exists(expected), Is.True, $"cargo build 后仍未找到 Rust ezcon: {err}");
        return expected;
    }

    private static string EnsureDotnetCliDll(string dotnet)
    {
        string proj = Path.Combine(RepoRoot, "src", "EasyCon2.CLI", "EasyCon2.CLI.csproj");
        foreach (string cfg in new[] { "Debug", "Release" })
        {
            string dll = Path.Combine(RepoRoot, "src", "EasyCon2.CLI", "bin", cfg, "net10.0", "EasyCon2.CLI.dll");
            if (File.Exists(dll))
                return dll;
        }
        RunExit(dotnet, $"build {Quote(proj)} --nologo -v q", RepoRoot, out _, out string err);
        string built = Path.Combine(RepoRoot, "src", "EasyCon2.CLI", "bin", "Debug", "net10.0", "EasyCon2.CLI.dll");
        Assert.That(File.Exists(built), Is.True, $"dotnet build CLI 后仍未找到 DLL: {err}");
        return built;
    }

    private static string EnsurePscDecomp()
    {
        foreach (string rel in new[] { Path.Combine("target", "release", "psc_decomp"), Path.Combine("target", "debug", "psc_decomp") })
        {
            string p = Path.Combine(PscDecompilerDir, rel);
            if (File.Exists(p))
                return p;
        }
        RunExit("cargo", "build --release", PscDecompilerDir, out _, out string err);
        string release = Path.Combine(PscDecompilerDir, "target", "release", "psc_decomp");
        Assert.That(File.Exists(release), Is.True, $"psc_decompiler 构建失败: {err}");
        return release;
    }

    [Test]
    public void CompileCli_DotNetAndRust_EmitByteIdenticalVmnForDecompiledScs()
    {
        AssertCrossCliOnDecompiledScs();
    }

    [Test]
    public void CompileCli_DotNetAndRust_EmitByteIdenticalVmnForLoopVariants()
    {
        const string source = """
            $n = 3
            $zero = 0
            FOR 0
                A 10
            NEXT
            FOR 1
                B 20
                CONTINUE
                A 999
            NEXT
            FOR 1
                B 30
                BREAK
            NEXT
            FOR $n
                B 50
            NEXT
            FOR $zero
                A 996
            NEXT
            FOR 2
                FOR 3
                    Y 60
                    IF $n > 1
                        $n = $n - 1
                        BREAK
                    ENDIF
                NEXT
            NEXT
            FOR $i = 1 TO 4
                A $i
                IF $i == 2
                    CONTINUE
                ENDIF
            NEXT
            FOR $i = 3 TO 1
                A 995
            NEXT
            FOR 5
                A 100
                WAIT 500
            NEXT
            FOR 3
                A DOWN
            NEXT
            FOR 2
                B 40
                WAIT $n
            NEXT
            RETURN 0
            """;

        string rustCli = EnsureRustEzcon();
        string dotnet = FindDotnetExe();
        string netCliDll = EnsureDotnetCliDll(dotnet);
        string tempDir = Path.Combine(Path.GetTempPath(), "ezcon-vmn-loops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string netIn = Path.Combine(tempDir, "net.ecs");
            string rustIn = Path.Combine(tempDir, "rust.ecs");
            File.WriteAllText(netIn, source);
            File.WriteAllText(rustIn, source);
            string netOut = Path.Combine(tempDir, "net.vmn");
            string rustOut = Path.Combine(tempDir, "rust.vmn");

            Assert.That(RunExit(dotnet, $"exec {Quote(netCliDll)} compile {Quote(netIn)} -o {Quote(netOut)}", tempDir, out _, out string netErr), Is.EqualTo(0), netErr);
            Assert.That(RunExit(rustCli, $"compile {Quote(rustIn)} -o {Quote(rustOut)}", tempDir, out _, out string rustErr), Is.EqualTo(0), rustErr);
            Assert.That(File.ReadAllBytes(netOut), Is.EqualTo(File.ReadAllBytes(rustOut)));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Test]
    public void CompileCli_DotNetAndRust_EmitByteIdenticalVmnForArithmeticAndBranches()
    {
        const string source = """
            _LIMIT = 50
            $g = 3
            IF $g > 2
                $g += 4
            ELIF $g == 1
                $g = 10
            ELSE
                $g = 0
            ENDIF
            
            FUNC addmul($a, $b): INT
                $t = $a * 2 + $b
                IF $t > 100
                    $t = $t - 50
                ELIF $t < 0
                    $t = -$t
                ENDIF
                RETURN $t
            ENDFUNC
            
            $x = addmul($g, 5)
            $y = ($g & 7) | ($x ^ 3)
            $z = ~$y + (-$g)
            $q = 17 \ 3
            $r = $x % 4
            $s = 1 << 3
            $t2 = 32 >> 2
            $g = $g + 1
            $g *= 2
            
            WHILE $g > 10
                $g = $g - 3
                IF $g == 7
                    CONTINUE
                ENDIF
                IF $g < 0
                    BREAK
                ENDIF
                WAIT $g
            END
            
            $g = 5
            UNTIL $g >= 12
                $g = $g + 2
                IF $g == 9
                    CONTINUE
                ENDIF
            END
            
            FOR $i = 1 TO 5
                $s += $i
                IF $i == 3
                    CONTINUE
                ENDIF
            NEXT
            
            B 15
            A 25
            LS UP, 15
            RS DOWN, $x
            WAIT $s
            A $g
            IF $s > _LIMIT
                A 12
            ELSE
                A 13
            ENDIF
            RETURN 0
            """;

        string rustCli = EnsureRustEzcon();
        string dotnet = FindDotnetExe();
        string netCliDll = EnsureDotnetCliDll(dotnet);
        string tempDir = Path.Combine(Path.GetTempPath(), "ezcon-vmn-syn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string netIn = Path.Combine(tempDir, "net.ecs");
            string rustIn = Path.Combine(tempDir, "rust.ecs");
            File.WriteAllText(netIn, source);
            File.WriteAllText(rustIn, source);
            string netOut = Path.Combine(tempDir, "net.vmn");
            string rustOut = Path.Combine(tempDir, "rust.vmn");

            Assert.That(RunExit(dotnet, $"exec {Quote(netCliDll)} compile {Quote(netIn)} -o {Quote(netOut)}", tempDir, out _, out string netErr), Is.EqualTo(0), netErr);
            Assert.That(RunExit(rustCli, $"compile {Quote(rustIn)} -o {Quote(rustOut)}", tempDir, out _, out string rustErr), Is.EqualTo(0), rustErr);
            Assert.That(File.ReadAllBytes(netOut), Is.EqualTo(File.ReadAllBytes(rustOut)));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Test]
    public void CompileCli_DotNetAndRust_EmitByteIdenticalVmnForFrameExamples()
    {
        string[] examples = ["光速过帧v1.4精准版.txt", "BDSP图鉴过帧v2.1光速过帧版.txt"];
        string examplesDir = Path.Combine(RepoRoot, "examples");
        string rustCli = EnsureRustEzcon();
        string dotnet = FindDotnetExe();
        string netCliDll = EnsureDotnetCliDll(dotnet);

        string tempDir = Path.Combine(Path.GetTempPath(), "ezcon-vmn-frame-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (string example in examples)
            {
                string srcPath = Path.Combine(examplesDir, example);
                Assert.That(File.Exists(srcPath), Is.True, $"缺少样本 {srcPath}");
                string netIn = Path.Combine(tempDir, example.Replace(".txt", ".net.ecs"));
                string rustIn = Path.Combine(tempDir, example.Replace(".txt", ".rust.ecs"));
                string source = File.ReadAllText(srcPath);
                File.WriteAllText(netIn, source);
                File.WriteAllText(rustIn, source);
                string netOut = Path.Combine(tempDir, "net.vmn");
                string rustOut = Path.Combine(tempDir, "rust.vmn");

                Assert.That(RunExit(dotnet, $"exec {Quote(netCliDll)} compile {Quote(netIn)} -o {Quote(netOut)}", tempDir, out _, out string netErr), Is.EqualTo(0), netErr);
                Assert.That(RunExit(rustCli, $"compile {Quote(rustIn)} -o {Quote(rustOut)}", tempDir, out _, out string rustErr), Is.EqualTo(0), rustErr);

                byte[] netBytes = File.ReadAllBytes(netOut);
                Assert.That(netBytes, Is.EqualTo(File.ReadAllBytes(rustOut)), $"两侧 compile 产物不一致: {example}");
                if (File.Exists(Path.Combine(RepoRoot, "src", "EasyCon.Vm", "native", "vmn-vm")) && !OperatingSystem.IsWindows())
                {
                    string runOut = Path.Combine(tempDir, "run.vmn");
                    File.WriteAllBytes(runOut, netBytes);
                    Assert.That(RunExit(Path.Combine(RepoRoot, "src", "EasyCon.Vm", "native", "vmn-vm"), $"run {Quote(runOut)} --max-steps 0", tempDir, out _, out _), Is.EqualTo(0), $"CVM 执行失败: {example}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Test]
    public void CompileCli_DefaultOutPathAndErrorContractAgreeOnBothSides()
    {
        string rustCli = EnsureRustEzcon();
        string dotnet = FindDotnetExe();
        string netCliDll = EnsureDotnetCliDll(dotnet);

        string tempDir = Path.Combine(Path.GetTempPath(), "ezcon-vmn-default-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string okSrc = Path.Combine(tempDir, "ok.ecs");
            File.WriteAllText(okSrc, "FOR 2\n    A 50\nNEXT\nWAIT 100\nRETURN 0\n");

            string okNetDir = Path.Combine(tempDir, "net");
            string okRustDir = Path.Combine(tempDir, "rust");
            Directory.CreateDirectory(okNetDir);
            Directory.CreateDirectory(okRustDir);
            string netCopy = Path.Combine(okNetDir, "ok.ecs");
            string rustCopy = Path.Combine(okRustDir, "ok.ecs");
            File.Copy(okSrc, netCopy);
            File.Copy(okSrc, rustCopy);

            Assert.That(RunExit(dotnet, $"exec {Quote(netCliDll)} compile {Quote(netCopy)}", okNetDir, out _, out string netErr), Is.EqualTo(0), netErr);
            Assert.That(RunExit(rustCli, $"compile {Quote(rustCopy)}", okRustDir, out _, out string rustErr), Is.EqualTo(0), rustErr);

            string netDefault = Path.ChangeExtension(netCopy, ".vmn");
            string rustDefault = Path.ChangeExtension(rustCopy, ".vmn");
            Assert.That(File.Exists(netDefault), Is.True);
            Assert.That(File.Exists(rustDefault), Is.True);
            Assert.That(File.ReadAllBytes(netDefault), Is.EqualTo(File.ReadAllBytes(rustDefault)));

            string badNet = Path.Combine(okNetDir, "bad.ecs");
            string badRust = Path.Combine(okRustDir, "bad.ecs");
            File.WriteAllText(badNet, "RETURN \"hello\"\n");
            File.WriteAllText(badRust, "RETURN \"hello\"\n");

            Assert.That(RunExit(dotnet, $"exec {Quote(netCliDll)} compile {Quote(badNet)}", okNetDir, out _, out _), Is.EqualTo(1));
            Assert.That(RunExit(rustCli, $"compile {Quote(badRust)}", okRustDir, out _, out _), Is.EqualTo(1));
            Assert.That(File.Exists(Path.ChangeExtension(badNet, ".vmn")), Is.False);
            Assert.That(File.Exists(Path.ChangeExtension(badRust, ".vmn")), Is.False);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void AssertCrossCliOnDecompiledScs()
    {
        if (!Directory.Exists(PscDecompilerDir))
            Assert.Ignore($"未找到同级 psc_decompiler 目录: {PscDecompilerDir}");
        string scsDir = Path.Combine(PscDecompilerDir, "tests", "fixtures");
        string[] fixtures = ["人森自动喂饭.scs", "火叶邮件复制.scs"];
        foreach (string f in fixtures)
            Assert.That(File.Exists(Path.Combine(scsDir, f)), Is.True, $"缺少样本 {f}");

        string decomp = EnsurePscDecomp();
        string rustCli = EnsureRustEzcon();
        string dotnet = FindDotnetExe();
        string netCliDll = EnsureDotnetCliDll(dotnet);

        string tempDir = Path.Combine(Path.GetTempPath(), "ezcon-vmn-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (string fixture in fixtures)
            {
                string scsPath = Path.Combine(scsDir, fixture);
                string ecsPath = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(fixture) + ".ecs");
                int decExit = RunExit(decomp, $"{Quote(scsPath)} -o {Quote(ecsPath)}", tempDir, out string decOut, out string decErr);
                Assert.That(decExit, Is.EqualTo(0), $"psc_decomp 失败: {decOut}\n{decErr}");

                string netOut = Path.Combine(tempDir, "net_" + fixture + ".vmn");
                string rustOut = Path.Combine(tempDir, "rust_" + fixture + ".vmn");

                int netExit = RunExit(dotnet, $"exec {Quote(netCliDll)} compile {Quote(ecsPath)} -o {Quote(netOut)}", tempDir, out string netStdout, out string netStderr);
                Assert.That(netExit, Is.EqualTo(0), $".NET compile 失败 ({fixture}):\n{netStdout}\n{netStderr}");

                int rustExit = RunExit(rustCli, $"compile {Quote(ecsPath)} -o {Quote(rustOut)}", tempDir, out string rustStdout, out string rustStderr);
                Assert.That(rustExit, Is.EqualTo(0), $"Rust compile 失败 ({fixture}):\n{rustStdout}\n{rustStderr}");

                byte[] netBytes = File.ReadAllBytes(netOut);
                byte[] rustBytes = File.ReadAllBytes(rustOut);
                Assert.That(netBytes, Is.EqualTo(rustBytes),
                    $"{fixture} 两侧 VMN 字节不一致: net={netBytes.Length}B rust={rustBytes.Length}B");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}