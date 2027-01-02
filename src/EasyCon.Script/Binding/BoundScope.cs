using EasyCon.Script.Runtime;
using EasyCon.Script.Symbols;
using System.Collections.Immutable;

namespace EasyCon.Script.Binding;

internal sealed class BoundScope(BoundScope? parent)
{
    private readonly Dictionary<string, VariableSymbol> _var_symbols = [];
    private readonly Dictionary<string, List<FunctionSymbol>> _fn_symbols = [];
    private readonly Dictionary<string, EcsStructDef> _structDefs = [];
    private ImmutableHashSet<string> _validExternalVariables = [];
    private Func<string, string?>? _labelFormatCheck;

    public BoundScope? Parent { get; } = parent;

    public bool TryDeclareStruct(string name, EcsStructDef def)
    {
        if (_structDefs.ContainsKey(name))
            return false;
        _structDefs[name] = def;
        return true;
    }

    public EcsStructDef? TryLookupStruct(string name)
    {
        if (_structDefs.TryGetValue(name, out var def))
            return def;
        return Parent?.TryLookupStruct(name);
    }

    public ImmutableDictionary<string, EcsStructDef> CollectAllStructDefs()
    {
        var result = new Dictionary<string, EcsStructDef>();
        CollectStructDefs(result);
        return result.ToImmutableDictionary();
    }

    private void CollectStructDefs(Dictionary<string, EcsStructDef> result)
    {
        foreach (var kv in _structDefs)
            result.TryAdd(kv.Key, kv.Value);
        Parent?.CollectStructDefs(result);
    }

    public bool TryDeclareVariable(VariableSymbol variable)
    {
        if (_var_symbols.ContainsKey(variable.Name))
            return false;

        _var_symbols.Add(variable.Name, variable);
        return true;
    }

    public VariableSymbol? TryLookupVar(string name)
    {
        if (_var_symbols.TryGetValue(name, out var symbol))
            return symbol;

        return Parent?.TryLookupVar(name);
    }

    /// <summary>返回当前 scope 中声明的变量名（不含父 scope）。</summary>
    public IEnumerable<string> GetDeclaredVariableNames() => _var_symbols.Keys;

    public bool TryDeclareFunction(FunctionSymbol function)
    {
        if (!_fn_symbols.TryGetValue(function.Name, out var list))
        {
            list = [];
            _fn_symbols[function.Name] = list;
        }

        foreach (var existing in list)
        {
            if (existing.Parameters.Length != function.Parameters.Length) continue;
            bool conflict = true;
            for (int i = 0; i < existing.Parameters.Length; i++)
            {
                if (!existing.Parameters[i].Type.Equals(function.Parameters[i].Type))
                {
                    conflict = false;
                    break;
                }
            }
            if (conflict) return false;
        }

        list.Add(function);
        return true;
    }

    public FunctionSymbol? TryLookupFunc(string name)
    {
        if (_fn_symbols.TryGetValue(name, out var list) && list.Count > 0)
            return list[0];

        return Parent?.TryLookupFunc(name);
    }

    public ImmutableArray<FunctionSymbol> TryLookupFuncs(string name)
    {
        if (_fn_symbols.TryGetValue(name, out var list))
            return [.. list];

        return Parent?.TryLookupFuncs(name) ?? [];
    }

    public bool TryFindoutLabel(string name)
    {
        if (_validExternalVariables.Contains(name)) return true;
        return Parent?.TryFindoutLabel(name) ?? false;
    }

    public void SetValidExternalVariables(ImmutableHashSet<string> validNames)
    {
        _validExternalVariables = validNames;
    }

    /// <summary>编译期标签格式校验委托（标签名 → 错误消息，null = 合格）；沿作用域链继承，null = 不校验。</summary>
    public Func<string, string?>? LabelFormatCheck => _labelFormatCheck ?? Parent?.LabelFormatCheck;

    public void SetLabelFormatCheck(Func<string, string?>? check)
    {
        _labelFormatCheck = check;
    }
}