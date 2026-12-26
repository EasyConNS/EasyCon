using SDL;

namespace EasyCon.SDLInput;

public sealed class SdlEventLoop : IDisposable
{
    private readonly object _lock = new();
    private readonly SDL_InitFlags _preferredFlags;
    private Thread? _thread;
    private volatile bool _running;
    private bool _initialized;

    public event Action<SDL_KeyboardEvent>? KeyEvent;
    public event Action<SDL_GamepadButtonEvent>? GamepadButtonEvent;
    public event Action<SDL_GamepadAxisEvent>? GamepadAxisEvent;
    public event Action<SDL_GamepadDeviceEvent>? GamepadDeviceEvent;

    /// <summary>
    /// 事件处理器抛出的异常经此上报（宿主接到日志）；后台线程上的未处理异常
    /// 会直接终止整个进程，因此 Dispatch 内必须兜住。未设置时静默忽略。
    /// </summary>
    public static Action<Exception>? HandlerException { get; set; }

    /// <summary>
    /// 非异常诊断信息（如初始化降级提示）经此上报；未设置时静默忽略。
    /// </summary>
    public static Action<string>? HandlerMessage { get; set; }

    public SdlEventLoop()
    {
        _preferredFlags = SdlInitPolicy.GetPreferredFlagsForCurrentPlatform();
    }

    /// <summary>
    /// 启动 SDL 事件循环并同步等待后台线程完成 SDL_Init：返回 false 表示初始化失败，
    /// 此时内部状态已复位，可再次调用重试。只有返回 true 后宿主才应访问 SDL 设备列表。
    /// </summary>
    public bool Start()
    {
        TaskCompletionSource<bool> initSignal;
        lock (_lock)
        {
            if (_running) return _initialized;
            initSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _running = true;
            _thread = new Thread(() => Run(initSignal)) { IsBackground = true, Name = "SDL3 Event Loop" };
            _thread.Start();
        }

        if (!initSignal.Task.Wait(TimeSpan.FromSeconds(5)))
        {
            HandlerMessage?.Invoke("SDL_Init 等待超时");
            return false;
        }

        lock (_lock)
        {
            return _initialized && _running;
        }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            thread = _thread;
        }

        // 有界等待：正常 1ms 轮询循环瞬间退出；若 SDL_PollEvent 卡死，
        // 不能让窗口关闭路径（UI 线程）无限冻结。线程为 IsBackground，残留无害。
        if (thread != null && thread != Thread.CurrentThread)
            thread.Join(TimeSpan.FromSeconds(2));

        lock (_lock)
        {
            if (_thread == thread)
                _thread = null;
        }
    }

    private void Run(TaskCompletionSource<bool> initSignal)
    {
        // SDL_Init 在 try 内并检查返回值：原生库缺失/初始化失败时上报而非
        // 让 DllNotFoundException 变成进程级未处理异常，或失败后静默空转
        bool initialized = false;
        try
        {
            initialized = TryInitialize(out SDL_InitFlags usedFlags);
            lock (_lock)
            {
                _initialized = initialized;
            }
            initSignal.TrySetResult(initialized);
            if (!initialized) return;

            // 全局键盘捕获（SDL 3.4.4+）：Windows 下 SDL 据此以 RAWINPUT+INPUTSINK 注册，
            // 不创建窗口、不抢焦点，任意前台应用下都能收到 SDL 键盘事件，且只观察不吞键
            // （不带 NOLEGACY/NOHOTKEYS，前台应用的正常按键流程不受影响）。
            // macOS 不初始化 VIDEO（Cocoa 只能在主线程），键盘走 VPadOverlay；
            // 其它平台/旧版 SDL 会忽略这两个 hint，回落到窗口焦点路径（VPadOverlay 聚焦仍可用）。
            if ((usedFlags & SDL_InitFlags.SDL_INIT_VIDEO) != 0)
            {
                SDL3.SDL_SetHint(SDL3.SDL_HINT_WINDOWS_RAW_KEYBOARD, "1");
                SDL3.SDL_SetHint(SDL3.SDL_HINT_WINDOWS_RAW_KEYBOARD_INPUTSINK, "1");
            }

            while (_running)
            {
                if (!PollEvents())
                    Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            initSignal.TrySetResult(false);
            HandlerException?.Invoke(ex);
        }
        finally
        {
            if (initialized)
                SDL3.SDL_Quit();

            lock (_lock)
            {
                if (_thread == Thread.CurrentThread)
                {
                    _running = false;
                    _initialized = false;
                    _thread = null;
                }
            }
        }
    }

    private bool TryInitialize(out SDL_InitFlags usedFlags)
    {
        SDL_InitFlags preferred = _preferredFlags;
        usedFlags = preferred;
        if (SDL3.SDL_Init(preferred))
            return true;

        string error = SDL3.SDL_GetError() ?? "未知错误";
        SDL_InitFlags? fallback = SdlInitPolicy.GetFallbackFlags(preferred);
        if (fallback is SDL_InitFlags fallbackFlags)
        {
            HandlerMessage?.Invoke($"SDL_Init(flags={preferred}) 失败: {error}；降级为 {fallbackFlags}");
            SDL3.SDL_Quit();
            if (SDL3.SDL_Init(fallbackFlags))
            {
                usedFlags = fallbackFlags;
                return true;
            }
            error = SDL3.SDL_GetError() ?? "未知错误";
        }

        HandlerException?.Invoke(new InvalidOperationException(
            $"SDL_Init 失败 (flags={preferred}): {error}"));
        return false;
    }

    private unsafe bool PollEvents()
    {
        bool any = false;
        SDL_Event ev;
        while ((bool)SDL3.SDL_PollEvent(&ev))
        {
            any = true;
            Dispatch(ev);
        }
        return any;
    }

    private void Dispatch(SDL_Event ev)
    {
        var t = (uint)ev.type;
        if (t == (uint)SDL_EventType.SDL_EVENT_KEY_DOWN || t == (uint)SDL_EventType.SDL_EVENT_KEY_UP)
        {
            if (!ev.key.repeat)
                SafeInvoke(KeyEvent, ev.key);
        }
        else if (t == (uint)SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_DOWN || t == (uint)SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_UP)
        {
            SafeInvoke(GamepadButtonEvent, ev.gbutton);
        }
        else if (t == (uint)SDL_EventType.SDL_EVENT_GAMEPAD_AXIS_MOTION)
        {
            SafeInvoke(GamepadAxisEvent, ev.gaxis);
        }
        else if (t == (uint)SDL_EventType.SDL_EVENT_GAMEPAD_ADDED || t == (uint)SDL_EventType.SDL_EVENT_GAMEPAD_REMOVED)
        {
            SafeInvoke(GamepadDeviceEvent, ev.gdevice);
        }
    }

    private static void SafeInvoke<T>(Action<T>? handlers, T arg)
    {
        try
        {
            handlers?.Invoke(arg);
        }
        catch (Exception ex)
        {
            HandlerException?.Invoke(ex);
        }
    }

    public void Dispose()
    {
        Stop();
    }
}