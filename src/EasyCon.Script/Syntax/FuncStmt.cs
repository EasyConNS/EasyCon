using System.Collections.Immutable;

namespace EasyCon.Script.Syntax;

internal sealed class FuncDeclBlock(FuncStmt declare, ImmutableArray<Statement> statements, EndBlockStmt end) : Statement(declare.Syntax)
{
    public override StatementKind Kind => StatementKind.FuncDeclBlock;
    public readonly FuncStmt Declare = declare;
    public ImmutableArray<Statement> Statements = statements;
    public readonly EndBlockStmt End = end;

    protected override string _GetString()
    {
        throw new NotImplementedException();
    }
}

internal sealed class TypeClauseSyntax(Token colonToken, Token identifier, bool isArray = false)
{
    public readonly Token Colon = colonToken;
    public readonly Token Identifier = identifier;
    public readonly bool IsArray = isArray;
    public string TypeName => IsArray ? Identifier.Value + "[]" : Identifier.Value;
}

class FuncStmt(Token identifier, ImmutableArray<ParameterSyntax> paramters, bool omitParn, TypeClauseSyntax? type) : StartBlockStmt(identifier)
{
    public override StatementKind Kind => StatementKind.FuncDecl;
    public readonly Token Identifier = identifier;
    public string Name => Identifier.Value;
    public ImmutableArray<ParameterSyntax> Paramters = paramters;
    public readonly TypeClauseSyntax? Type = type;

    protected override string _GetString()
    {
        var parm = string.Join(", ", Paramters.Select(arg => arg.ToString()));
        parm = Paramters.Length == 0 && !omitParn ? "" : $"({parm})";
        var type = Type == null ? "" : $": {Type.TypeName.ToUpper()}";
        return $"FUNC {Name}{parm}{type}";
    }
}

internal sealed class ParameterSyntax(VariableExpr varExpr, TypeClauseSyntax? type, BaseExpr? defaultValue = null)
{
    public readonly VariableExpr Identifier = varExpr;
    public readonly BaseExpr? Default = defaultValue;
    public readonly TypeClauseSyntax? Type = type;

    public override string ToString()
    {
        var type = Type == null ? "" : $": {Type.TypeName.ToUpper()}";
        return Identifier.GetCodeText() + type + (Default == null ? "" : $" = {Default.GetCodeText()}");
    }
}

class EndFuncStmt(Token syntax) : EndBlockStmt(syntax)
{
    public override StatementKind Kind => StatementKind.EndFuncStmt;
    protected override string _GetString() => "ENDFUNC";
}

class ReturnStmt(Token syntax, BaseExpr? expression = null) : Statement(syntax)
{
    public readonly BaseExpr? Expression = expression;
    protected override string _GetString()
    {
        return $"RETURN {Expression?.GetCodeText()}".TrimEnd();
    }
}

sealed class CallStmt(CallExpression call, bool explicitCall = false) : Statement(call.Identifier)
{
    public readonly CallExpression Call = call;
    protected override string _GetString() => (explicitCall ? "CALL " : "") + Call.GetCodeText();
}