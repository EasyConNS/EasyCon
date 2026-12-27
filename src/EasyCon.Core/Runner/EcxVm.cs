using EasyCon.Core.Capabilities;
using EasyCon.Script;
using EasyCon.Script.Binding;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Symbols;
using EasyScript;
using System.Collections.Immutable;
using System.Diagnostics;

namespace EasyCon.Core.Runner;

/// <summary>
/// 桌面 ECX 执行桥（统一链路的执行端，docs/Pipeline.md）：
/// 把能力集（<see cref="CapabilitySet"/>，输入/控制台/环境/文件/采集/视觉/OCR/推理）
/// 装配成 <see cref="EcxHost"/> 委托与评估桥，用 <see cref="EcxInterpreter"/> 执行
/// <see cref="EcxImage"/>，并把 VM 错误码映射回 <see cref="ScriptException"/>。
/// 事件语义与金标准 SsaEvaluator 逐项对齐（对拍测试锁定）。
/// </summary>
public static class EcxVm
{
    /// <summary>
    /// 能力集执行入口：由 <see cref="CapabilitySet"/> 生成 host 委托与评估桥
    /// （能力模型纯属 PC 装配层，VM 核不感知）。执行到完成/取消/出错，
    /// 返回入口函数返回值（顶层 RETURN）。
    /// </summary>
    /// <param name="nativeSymbols">全项目 extern 符号（FFI 原生按名分发的签名来源）。</param>
    public static Value Run(EcxImage image, CapabilitySet capabilities, CancellationToken token,
        string[]? args = null, ImmutableArray<FunctionSymbol> nativeSymbols = default)
    {
        // 预热等待原语：一次性校准必须在脚本计时窗口之外完成，否则首个 WAIT 会被冷启动开销拖慢
        CustomDelay.WarmUp();
        var startTimestamp = Stopwatch.GetTimestamp();
        var rand = new Random();

        var externMap = new Dictionary<(string Lib, string Name), FunctionSymbol>();
        foreach (var sym in nativeSymbols)
        {
            if (string.Equals(sym.LibraryName, "internal", StringComparison.Ordinal))
                continue;
            externMap.TryAdd((sym.LibraryName, sym.ExternalName), sym);
        }
        NativeLoader? loader = null;
        IAudioSession? audio = null;

        var host = BuildHost(capabilities, token, args, startTimestamp, rand);
        host.Native = (name, argv, ctx) =>
        {
            if (name is "AUDIO_LOAD" or "AUDIO_SCORE" or "AUDIO_UNLOAD")
                return ctx.FromValue(BuiltinCallable.InvokeAudio(name, ToValues(argv, ctx), audio, token));
            // 内建/采集洞：复用金标准的 BuiltinCallable 实现（文件 IO/ENCODE/JQ 等）
            if (BuiltinMap.TryGetValue(name, out var callable))
                return ctx.FromValue(callable.Invoke(ToValues(argv, ctx), capabilities, token));

            // FFI：按名分发（BytecodeEncoder.BuildNativeName → "库!导出名"）
            var bang = name.IndexOf('!');
            if (bang > 0
                && externMap.TryGetValue((name[..bang], name[(bang + 1)..]), out var sym))
            {
                loader ??= new NativeLoader();
                var fn = loader.ResolveFunction(sym);
                return ctx.FromValue(fn.Invoke(ToValues(argv, ctx), capabilities, token));
            }
            return null;   // → ERR_NOSUCHNATIVE
        };

        try
        {
            token.ThrowIfCancellationRequested();
            if ((image.Features & EcsImageFeatures.Audio) != 0)
            {
                IAudioService service = capabilities.Audio
                    ?? throw new InvalidOperationException("当前宿主未提供脚本音频能力 AUDIO_LOAD/AUDIO_SCORE/AUDIO_UNLOAD；请使用已连接游戏音频的桌面 GUI。");
                audio = service.BeginRun(token);
            }
            int code = EcxInterpreter.Run(image, host, out _, out var errorFunc, out var errorPc, out var result, token);
            if (code == EcxInterpreter.OK)
            {
                audio?.CheckHealth(token);
                return result;
            }
            if (code == EcxInterpreter.CANCELLED)
                throw new OperationCanceledException(token);
            // Address 语义 = 源码行（1 基，经行号表映射；无表回退 0），pc 保留在消息里供诊断
            var faultFunc = errorFunc >= 0 && errorFunc < image.Functions.Count ? image.Functions[errorFunc] : null;
            var sourceLine = faultFunc?.LineAt(errorPc) ?? 0;
            throw new ScriptException(
                $"!!运行出错!!{Describe(code)}（函数 {image.FunctionName(errorFunc)}，指令 {errorPc}）", sourceLine);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ScriptException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 宿主委托（视觉匹配/BEEP/原生 FFI 等）抛出的异常不带 VM 错误码，
            // 在此统一包装成 ScriptException，兑现 IScriptSession 的错误契约
            throw new ScriptException($"!!运行出错!!宿主能力异常: {ex.Message}");
        }
        finally
        {
            audio?.Dispose();
            DesktopFileSystem.Instance.CloseAllFiles();
        }
    }

    static EcxHost BuildHost(CapabilitySet capabilities, CancellationToken token, string[]? args,
        long startTimestamp, Random rand)
    {
        IPadInput? input = capabilities.Input;
        IVisionService? vision = capabilities.Vision;
        IConsoleIo? console = capabilities.Console;
        return new EcxHost
        {
            Args = capabilities.Environment?.Args ?? args ?? [],
            AppDir = capabilities.Environment?.AppDir ?? AppDomain.CurrentDomain.BaseDirectory,   // __APP__
            WaitMs = ms => WaitScriptClock(ms, startTimestamp, token),
            TimeMs = () => (int)((Stopwatch.GetTimestamp() - startTimestamp) * 1000 / Stopwatch.Frequency),
            Rand = max => rand.Next(max),
            ImgLabel = name => vision != null
                ? vision.MatchLabel(name)
                : throw new Exception("图像标签匹配器未初始化"),
            Print = (s, newline) => console?.Print(s, newline),
            Alert = s => console?.Alert(s),
            ReadLine = () => console != null ? console.ReadLine() : Console.ReadLine() ?? "",
            Key = (k, d) => input?.ClickButtons((GamePadKey)k, d, token),
            KeyState = (k, d) =>
            {
                if (d != 0)
                    input?.PressButtons((GamePadKey)k);
                else
                    input?.ReleaseButtons((GamePadKey)k);
            },
            StickSet = (s, x, y) => input?.SetStick(s == 1 ? GamePadKey.RS : GamePadKey.LS, (byte)x, (byte)y),
            StickClick = (s, x, y, d) => input?.ClickStick(s == 1 ? GamePadKey.RS : GamePadKey.LS, (byte)x, (byte)y, d, token),
            Amiibo = i => input?.ChangeAmiibo((uint)i),
            Beep = (f, d) =>
            {
                if (f is < 37 or > 32767)
                    throw new Exception("BEEP参数freq范围不正确(37~32767)");
                if (console != null)
                    console.Beep(f, d);
                else
                    Console.Beep(f, d);
            },
        };
    }

    /// <summary>
    /// 脚本 WAIT 的等待实现：与 TIME() 共用同一单调时钟栅格，
    /// 等待结束时脚本时钟恰好前进 <paramref name="milliseconds"/> 毫秒，
    /// 消除 TIME() 整数毫秒截断带来的 ±1ms 抖动。
    /// </summary>
    static void WaitScriptClock(int milliseconds, long startTimestamp, CancellationToken token)
    {
        if (milliseconds <= 0)
        {
            token.ThrowIfCancellationRequested();
            return;
        }
        long elapsedMs = (Stopwatch.GetTimestamp() - startTimestamp) * 1000 / Stopwatch.Frequency;
        long deadline = startTimestamp + (elapsedMs + milliseconds) * Stopwatch.Frequency / 1000;
        CustomDelay.WaitUntil(deadline, token);
    }

    static readonly Dictionary<string, ICallable> BuiltinMap =
        BuiltinCallable.GetAll().Concat(BuiltinCallable.GetCaptureHoleCallables())
            .ToDictionary(t => t.Symbol.Name, t => (ICallable)t.Callable, StringComparer.Ordinal);

    static Value[] ToValues(TaggedValue[] argv, EcxNativeContext ctx)
    {
        var args = new Value[argv.Length];
        for (int i = 0; i < argv.Length; i++)
            args[i] = ctx.ToValue(argv[i]);
        return args;
    }

    static string Describe(int code) => code switch
    {
        EcxInterpreter.ERR_OPCODE => "非法操作码",
        EcxInterpreter.ERR_SLOT => "槽位/索引越界",
        EcxInterpreter.ERR_DIVZERO => "整数除零",
        EcxInterpreter.ERR_INDEX => "下标越界",
        EcxInterpreter.ERR_TYPE => "类型错误",
        EcxInterpreter.ERR_DEPTH => "调用深度超限",
        EcxInterpreter.ERR_NOSUCHNATIVE => "原生函数未实现",
        EcxInterpreter.ERR_OOM => "解释器内存不足",
        _ => $"虚拟机错误码 {code}",
    };
}