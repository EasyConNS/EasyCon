#nullable enable

using EasyCon.Core.Capabilities;
using EasyScript;
using Python.Runtime;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace EasyCon.Python;

/// <summary>
/// Python 侧 <c>easycon._bridge</c> 访问的唯一入口。所有方法在持有 GIL 的脚本线程上执行，
/// 仅把已注入的能力端口暴露给 Python，不开放任何任意 C# 类型或静态程序集加载。
/// </summary>
public sealed class PythonBridge
{
    private readonly IReadOnlyDictionary<string, object?> _ports;
    private readonly CancellationToken _token;
    private readonly IAudioService? _audioService;
    private readonly object _audioGate = new();
    private IAudioSession? _audioSession;
    private int _disposed;

    internal PythonBridge(IReadOnlyDictionary<string, object?> ports, CancellationToken token)
    {
        _ports = ports;
        _token = token;
        if (ports.TryGetValue("audio", out object? audio) && audio is IAudioService audioSvc)
        {
            _audioService = audioSvc;
        }
    }

    public string DescribePorts()
        => PythonPortCatalog.SerializeDescriptor(port => _ports.TryGetValue(port, out object? v) && v is not null);

    public bool IsCancelled() => _token.IsCancellationRequested;

    public void CheckCancel() => EnsureActive();

    public void Delay(int milliseconds)
    {
        EnsureActive();
        if (milliseconds < 0)
        {
            throw new PythonBridgeArgumentException($"delay 时长不能为负：{milliseconds}");
        }

        if (milliseconds == 0)
        {
            Thread.Yield();
            return;
        }

        // Cooperative script thread owns the GIL; timers on other Python threads are not supported.
        if (_token.WaitHandle.WaitOne(milliseconds))
        {
            throw new PythonCancelledException(_token);
        }
    }

    public void Invalidate()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_audioGate)
        {
            try
            {
                _audioSession?.Dispose();
            }
            catch
            {
                // Teardown must never throw back into Python teardown.
            }

            _audioSession = null;
        }
    }

    public void WriteLine(string line, bool isError)
    {
        try
        {
            IConsoleIo? console = GetConsole();
            if (console is not null)
            {
                console.Print(line, true);
            }
            else if (isError)
            {
                Console.Error.WriteLine(line);
            }
            else
            {
                Console.Out.WriteLine(line);
            }
        }
        catch
        {
            // Never let teardown logging crash the interpreter.
        }
    }

    public void WriteRaw(string text, bool isError)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            IConsoleIo? console = GetConsole();
            if (console is not null)
            {
                console.Print(text, false);
            }
            else if (isError)
            {
                Console.Error.Write(text);
                Console.Error.Flush();
            }
            else
            {
                Console.Out.Write(text);
                Console.Out.Flush();
            }
        }
        catch
        {
        }
    }

    // Python passes id(args_tuple) as a plain int so pythonnet never marshals PyObject across its
    // Python->C# method binder (which segfaults on PyObject parameters in pythonnet 3.2.1).
    private static readonly ConstructorInfo PyObjectFromPointerCtor = typeof(PyObject).GetConstructor(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
        binder: null,
        types: new[] { typeof(IntPtr), typeof(bool) },
        modifiers: null)!;

    public string Invoke(string port, string method, long argsTuplePtr)
    {
        using (Py.GIL())
        {
            PyObject? tup = null;
            List<PyObject>? items = null;
            try
            {
                tup = (PyObject)PyObjectFromPointerCtor.Invoke(new object[] { (IntPtr)argsTuplePtr, false });
                items = MaterializeTuple(tup);
                object? result = InvokeCore(port, method, items);
                return SerializeResult(result);
            }
            finally
            {
                if (items is not null)
                {
                    foreach (PyObject item in items)
                    {
                        item.Dispose();
                    }
                }

                tup?.Dispose();
            }
        }
    }

    private object? InvokeCore(string port, string method, IReadOnlyList<PyObject> pyItems)
    {
        EnsureActive();
        PythonPortModel model = PythonPortCatalog.Models.FirstOrDefault(p =>
            string.Equals(p.Port, port, StringComparison.OrdinalIgnoreCase))
            ?? throw new PythonBridgeArgumentException($"未知能力端口 '{port}'");

        PythonMemberModel member = model.Members.FirstOrDefault(mm =>
            string.Equals(mm.Name, method, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mm.ClrMethodName, method, StringComparison.OrdinalIgnoreCase))
            ?? throw new PythonBridgeArgumentException($"端口 '{port}' 不存在成员 '{method}'");

        object? target = ResolveTarget(model.Port, member);
        try
        {
            if (member.Kind == "property")
            {
                return member.Method?.Invoke(target, null);
            }

            if (member.CustomBinder is PythonCustomBinder.PadClickButtons
                or PythonCustomBinder.PadPressButtons
                or PythonCustomBinder.PadReleaseButtons
                or PythonCustomBinder.PadClickStick
                or PythonCustomBinder.PadSetStick)
            {
                if (target is not IPadInput pad)
                {
                    throw new NotSupportedException("能力端口 'pad' 在当前脚本会话中不可用（未注入、未授权或硬件未连接）。");
                }

                return InvokePad(pad, member, pyItems);
            }

            object?[] clrArgs = BuildClrArguments(member, pyItems);
            return member.Method!.Invoke(target, clrArgs);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            Exception inner = tie.InnerException;
            if (inner is OperationCanceledException)
            {
                throw new PythonCancelledException(_token);
            }

            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    private static List<PyObject> MaterializeTuple(PyObject tuple)
    {
        long count = tuple.Length();
        var list = new List<PyObject>((int)count);
        for (long i = 0; i < count; i++)
        {
            list.Add(tuple.GetItem((int)i));
        }

        return list;
    }

    private object? ResolveTarget(string portName, PythonMemberModel member)
    {
        if (member.CustomBinder == PythonCustomBinder.AudioMethod)
        {
            return GetAudioSession();
        }

        if (_ports.TryGetValue(portName, out object? target) && target is not null)
        {
            return target;
        }

        throw new NotSupportedException($"能力端口 '{portName}' 在当前脚本会话中不可用（未注入、未授权或硬件未连接）。");
    }

    private IAudioSession GetAudioSession()
    {
        if (_audioService is null)
        {
            throw new NotSupportedException("audio 端口不可用：宿主未提供音频捕获服务。");
        }

        lock (_audioGate)
        {
            if (_disposed == 1)
            {
                throw new ObjectDisposedException("easycon", "easycon session capabilities have been released.");
            }

            return _audioSession ??= _audioService.BeginRun(_token);
        }
    }

    private IConsoleIo? GetConsole()
        => _ports.TryGetValue("console", out object? value) ? value as IConsoleIo : null;


    private object?[] BuildClrArguments(PythonMemberModel member, IReadOnlyList<PyObject> pyArgs)
    {
        EnsureArgCount(member, pyArgs);

        switch (member.CustomBinder)
        {
            case PythonCustomBinder.OcrInit:
                return new object?[] { BuildOcrConfig(pyArgs[0]) };
            case PythonCustomBinder.OcrRecognize:
                return new object?[]
                {
                    ConvertValue(pyArgs[0], typeof(ImageRef)),
                    ConvertValue(pyArgs[1], typeof(int)),
                    ConvertValue(pyArgs[2], typeof(int)),
                    ConvertValue(pyArgs[3], typeof(int)),
                    ConvertValue(pyArgs[4], typeof(int)),
                    PythonPortCatalog.GetTypeName(pyArgs[5]) == "NoneType" ? null : ConvertValue(pyArgs[5], typeof(string)),
                };
        }

        var result = new object?[member.AllClrParams.Count];
        int pyIndex = 0;
        for (int i = 0; i < member.AllClrParams.Count; i++)
        {
            ParameterInfo p = member.AllClrParams[i];
            if (p.ParameterType == typeof(CancellationToken))
            {
                result[i] = _token;
            }
            else
            {
                result[i] = ConvertValue(pyArgs[pyIndex], p.ParameterType);
                pyIndex++;
            }
        }

        return result;
    }

    private static void EnsureArgCount(PythonMemberModel member, IReadOnlyList<PyObject> pyArgs)
    {
        if (pyArgs.Count != member.Params.Count)
        {
            throw new PythonBridgeArgumentException(
                $"{member.Name} 参数数量错误：期望 {member.Params.Count}，实收 {pyArgs.Count}");
        }
    }

    private object? InvokePad(IPadInput pad, PythonMemberModel member, IReadOnlyList<PyObject> pyArgs)
    {
        EnsureArgCount(member, pyArgs);
        switch (member.CustomBinder)
        {
            case PythonCustomBinder.PadClickButtons:
                {
                    IReadOnlyList<GamePadKey> keys = PythonPadButtons.DecodeButtons(PythonPortCatalog.ReadPadMask(pyArgs[0]));
                    int duration = (int)ConvertValue(pyArgs[1], typeof(int));
                    PadClick(pad, keys, duration);
                    return null;
                }

            case PythonCustomBinder.PadPressButtons:
                {
                    IReadOnlyList<GamePadKey> keys = PythonPadButtons.DecodeButtons(PythonPortCatalog.ReadPadMask(pyArgs[0]));
                    PadPress(pad, keys);
                    return null;
                }

            case PythonCustomBinder.PadReleaseButtons:
                {
                    IReadOnlyList<GamePadKey> keys = PythonPadButtons.DecodeButtons(PythonPortCatalog.ReadPadMask(pyArgs[0]));
                    PadRelease(pad, keys);
                    return null;
                }

            case PythonCustomBinder.PadClickStick:
                {
                    GamePadKey stick = PythonPadButtons.DecodeStick(PythonPortCatalog.ReadPadMask(pyArgs[0]));
                    byte x = (byte)ConvertValue(pyArgs[1], typeof(byte));
                    byte y = (byte)ConvertValue(pyArgs[2], typeof(byte));
                    int duration = (int)ConvertValue(pyArgs[3], typeof(int));
                    if (duration < 0)
                    {
                        throw new PythonBridgeArgumentException($"按键持续时间不能为负：{duration}");
                    }

                    pad.ClickStick(stick, x, y, duration, _token);
                    return null;
                }

            case PythonCustomBinder.PadSetStick:
                {
                    GamePadKey stick = PythonPadButtons.DecodeStick(PythonPortCatalog.ReadPadMask(pyArgs[0]));
                    byte x = (byte)ConvertValue(pyArgs[1], typeof(byte));
                    byte y = (byte)ConvertValue(pyArgs[2], typeof(byte));
                    pad.SetStick(stick, x, y);
                    return null;
                }

            default:
                throw new InvalidOperationException($"未知的 pad 绑定器 {member.CustomBinder}");
        }
    }

    private void PadClick(IPadInput pad, IReadOnlyList<GamePadKey> keys, int duration)
    {
        if (duration < 0)
        {
            throw new PythonBridgeArgumentException($"按键持续时间不能为负：{duration}");
        }

        if (keys.Count == 1)
        {
            pad.ClickButtons(keys[0], duration, _token);
            return;
        }

        var pressed = new List<GamePadKey>(keys.Count);
        Exception? primary = null;
        try
        {
            foreach (GamePadKey key in keys)
            {
                pad.PressButtons(key);
                pressed.Add(key);
            }

            if (duration > 0 && _token.WaitHandle.WaitOne(duration))
            {
                throw new PythonCancelledException(_token);
            }
        }
        catch (Exception ex)
        {
            primary = ex;
        }

        Exception? releaseFailure = ReleaseKeys(pad, pressed);
        if (primary is not null)
        {
            ExceptionDispatchInfo.Capture(primary).Throw();
        }

        if (releaseFailure is not null)
        {
            ExceptionDispatchInfo.Capture(releaseFailure).Throw();
        }
    }

    private static void PadPress(IPadInput pad, IReadOnlyList<GamePadKey> keys)
    {
        if (keys.Count == 1)
        {
            pad.PressButtons(keys[0]);
            return;
        }

        var pressed = new List<GamePadKey>(keys.Count);
        try
        {
            foreach (GamePadKey key in keys)
            {
                pad.PressButtons(key);
                pressed.Add(key);
            }
        }
        catch (Exception ex)
        {
            _ = ReleaseKeys(pad, pressed);
            ExceptionDispatchInfo.Capture(ex).Throw();
        }
    }

    private static void PadRelease(IPadInput pad, IReadOnlyList<GamePadKey> keys)
    {
        Exception? failure = ReleaseKeys(pad, keys);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static Exception? ReleaseKeys(IPadInput pad, IReadOnlyList<GamePadKey> keys)
    {
        Exception? failure = null;
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            try
            {
                pad.ReleaseButtons(keys[i]);
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
        }

        return failure;
    }

    private static object ConvertValue(PyObject value, Type type)
        => PythonPortCatalog.ConvertArgument(value, type)
           ?? (type.IsValueType ? Activator.CreateInstance(type)! : throw new PythonBridgeArgumentException("参数不能为 None"));

    private static OcrConfig BuildOcrConfig(PyObject arg)
    {
        string kind = PythonPortCatalog.GetTypeName(arg);
        if (kind == "NoneType")
        {
            return new OcrConfig();
        }

        if (kind == "str")
        {
            return new OcrConfig { Language = arg.As<string>() ?? "" };
        }

        string? language = GetDictString(arg, "language") ?? GetDictString(arg, "lang");
        string? modelPath = GetDictString(arg, "model_path") ?? GetDictString(arg, "model");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        using PyObject opts = arg.InvokeMethod("get", new PyObject[] { new PyString("options"), MakeNone() });
        if (PythonPortCatalog.GetTypeName(opts) == "dict")
        {
            foreach (PyObject key in PythonPortCatalog.Materialize(opts))
            {
                using (key)
                {
                    using PyObject val = opts.InvokeMethod("get", new PyObject[] { key, MakeNone() });
                    string? ks = key.As<string>();
                    string? vs = val.As<string>();
                    if (ks is not null && vs is not null) options[ks] = vs;
                }
            }
        }

        return new OcrConfig
        {
            Language = language ?? "",
            ModelPath = modelPath,
            Options = options,
        };
    }

    private static string? GetDictString(PyObject dict, string key)
    {
        using PyObject value = dict.InvokeMethod("get", new PyObject[] { new PyString(key), MakeNone() });
        return PythonPortCatalog.GetTypeName(value) == "NoneType" ? null : value.As<string>();
    }

    private static PyObject MakeNone()
    {
        using PyObject builtins = Py.Import("builtins");
        return builtins.GetAttr("None");
    }

    private static string SerializeResult(object? result)
        => result is null ? "null" : JsonSerializer.Serialize(result, result.GetType());


    private static PyObject ToPyList(IEnumerable<PyObject?> items)
    {
        using var list = new PyList();
        foreach (PyObject? item in items)
        {
            if (item is not null)
            {
                list.Append(item);
                item.Dispose();
            }
        }

        return list;
    }

    private void EnsureActive()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException("easycon", "easycon session capabilities have been released.");
        }

        if (_token.IsCancellationRequested)
        {
            throw new PythonCancelledException(_token);
        }
    }
}