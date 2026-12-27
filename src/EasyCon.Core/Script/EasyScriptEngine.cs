using EasyCon.Core.Capabilities;
using EasyCon.Core.Runner;
using EasyCon.Script;

namespace EasyCon.Core.Script;

/// <summary>
/// <see cref="IScriptEngine"/> 默认实现：Compilation 模块管线编译 → EcxVm 能力装配执行。
/// 编译选项经 <see cref="ScriptHostOptions.Compile"/> 传入（编译恒现编，无缓存）。
/// </summary>
public sealed class EasyScriptEngine : IScriptEngine
{
    public IScriptSession FromSource(string code, ScriptHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new Session(Compilation.CompileSource(code, options.Compile), options);
    }

    public IScriptSession FromSource(string code, string fileName, ScriptHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new Session(Compilation.CompileSource(code, fileName, options.Compile), options);
    }

    public IScriptSession LoadFile(string path, ScriptHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new Session(Compilation.CompileFile(path, options.Compile), options);
    }

    sealed class Session(CompileResult result, ScriptHostOptions options) : IScriptSession
    {
        public CompileResult Info => result;

        public void Run(CancellationToken cancellationToken, CapabilitySet? capabilities = null)
        {
            if (result.Image is null)
                return;
            // PC 侧只走抽象级 SSA 执行器（不再执行 ECX1 寄存器字节码）
            SsaVm.Run(result, capabilities ?? options.Capabilities, cancellationToken, options.Args);
        }
    }
}