using EasyCon.Script.Symbols;
using EasyCon.Script.Syntax;
using System.Collections.Immutable;

namespace EasyCon.Script.Binding;

internal sealed partial class Binder
{
    #region 多态内置函数类型解析

    private (ScriptType[] ParamTypes, ScriptType ReturnType) ResolveCallTypes(FunctionSymbol function, ImmutableArray<BoundExpr> arguments)
    {
        var paramTypes = new ScriptType[arguments.Length];
        for (int i = 0; i < arguments.Length && i < function.Parameters.Length; i++)
        {
            paramTypes[i] = function.Parameters[i].Type.Equals(ScriptType.Any)
                ? arguments[i].Type
                : function.Parameters[i].Type;
        }

        if (function.Name == "APPEND" && arguments.Length >= 2 && arguments[0].Type is ArrayType at)
        {
            paramTypes[0] = arguments[0].Type;
            paramTypes[1] = at.ElementType;
            return (paramTypes, arguments[0].Type);
        }

        var returnType = function.ReturnType.Equals(ScriptType.Any)
            ? arguments[0].Type
            : function.ReturnType;

        return (paramTypes, returnType);
    }

    #endregion

    #region 调用表达式绑定

    private BoundExpr BuildCallWithTypeConversion(AstNode syntax, FunctionSymbol function, ImmutableArray<BoundExpr> boundArgs)
    {
        if (BuiltinFunctions.RequiresCapture(function))
            _ilNames.Add(BuiltinFunctions.CapturePlaceholder);

        var (instParams, instReturn) = ResolveCallTypes(function, boundArgs);

        var finalArgs = ImmutableArray.CreateBuilder<BoundExpr>();
        for (int i = 0; i < function.Parameters.Length; i++)
        {
            var param = function.Parameters[i];

            if (i < boundArgs.Length)
            {
                finalArgs.Add(BindConversion(boundArgs[i], instParams[i], function.Name));
            }
            else if (param.HasDefaultValue)
            {
                finalArgs.Add(new BoundLiteralExpression(syntax!, param.DefaultValue, param.Type));
            }
        }

        return new BoundCallExpression(syntax, function, finalArgs.ToImmutable(), instReturn);
    }

    private FunctionSymbol? ResolveOverload(AstNode syntax, string name, ImmutableArray<FunctionSymbol> candidates, ImmutableArray<BoundExpr> boundArgs)
    {
        if (candidates.Length == 1)
        {
            var c = candidates[0];
            if (!MatchesArgCount(c, boundArgs.Length))
            {
                _diagnostics.ReportFunctionArgumentCountMismatch(syntax.Syntax.Location, c);
                return null;
            }
            return c;
        }

        FunctionSymbol? best = null;
        int bestScore = -1;
        bool ambiguous = false;

        foreach (var candidate in candidates)
        {
            if (!MatchesArgCount(candidate, boundArgs.Length))
                continue;

            int score = 0;
            bool eliminated = false;
            for (int i = 0; i < boundArgs.Length; i++)
            {
                var paramType = candidate.Parameters[i].Type;
                var argType = boundArgs[i].Type;

                if (paramType.Equals(ScriptType.Any))
                {
                    score += 1;
                }
                else if (paramType.IsAssignableFrom(argType))
                {
                    score += 2;
                }
                else if (paramType != ScriptType.String)
                {
                    eliminated = true;
                    break;
                }
            }

            if (eliminated) continue;

            // 同等类型匹配时优先选用省略参数较少的重载。
            if (score > bestScore || (score == bestScore && candidate.Parameters.Length < best!.Parameters.Length))
            {
                bestScore = score;
                best = candidate;
                ambiguous = false;
            }
            else if (score == bestScore && candidate.Parameters.Length == best!.Parameters.Length)
            {
                ambiguous = true;
            }
        }

        if (best == null)
        {
            _diagnostics.ReportNoMatchingOverload(syntax.Syntax.Location, name,
                [.. boundArgs.Select(a => a.Type)]);
            return null;
        }

        if (ambiguous)
        {
            _diagnostics.ReportAmbiguousCall(syntax.Syntax.Location, name,
                [.. candidates.Where(c => MatchesArgCount(c, boundArgs.Length))]);
            return null;
        }

        return best;
    }

    private static bool MatchesArgCount(FunctionSymbol fn, int argCount)
    {
        int minArgs = fn.Parameters.Count(p => !p.HasDefaultValue);
        int maxArgs = fn.Parameters.Length;
        return argCount >= minArgs && argCount <= maxArgs;
    }

    private BoundExpr BindCallExpression(CallExpression syntax)
    {
        BoundScope scope = _scope;
        string name = syntax.Identifier.Value;
        if (syntax.Namespace is Token ns)
        {
            if (_resolution?.ModuleScopes == null || !_resolution.ModuleScopes.TryGetValue(ns.Value, out scope))
            {
                _diagnostics.ReportNamespaceNotFound(ns.Location, ns.Value);
                return new BoundErrorExpression(syntax);
            }
        }
        else
            name = BuiltinFunctions.CanonicalName(name);

        var candidates = scope.TryLookupFuncs(name);
        if (candidates.IsEmpty)
        {
            if (syntax.Namespace != null)
                _diagnostics.ReportFunctionNotFoundInNamespace(syntax.Syntax.Location, name, syntax.Namespace.Value);
            else
                _diagnostics.ReportFunctionNotFound(syntax.Syntax.Location, name);
            return new BoundErrorExpression(syntax);
        }

        var args = syntax.Arguments.Select(BindExpression).ToImmutableArray();
        FunctionSymbol? function = ResolveOverload(syntax, name, candidates, args);
        if (function == null) return new BoundErrorExpression(syntax);
        EnsureFunctionBodyBound(function);
        return BuildCallWithTypeConversion(syntax, function, args);
    }

    private BoundStmt BindCallStatement(CallStmt syntax) => new BoundExprStatement(syntax, BindCallExpression(syntax.Call));

    #endregion
}