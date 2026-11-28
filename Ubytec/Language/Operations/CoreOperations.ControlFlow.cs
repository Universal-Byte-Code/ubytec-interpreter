using static Ubytec.Language.Syntax.TypeSystem.Types;
using System.Globalization;
using System.Text;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;

namespace Ubytec.Language.Operations;

public static partial class CoreOperations
{
    private static bool TryTokenCondition(Ubytec.Language.Syntax.Model.SyntaxToken[] tokens,
        out Ubytec.Language.Syntax.Model.SyntaxExpression? expression,
        out Ubytec.Language.Syntax.TypeSystem.Types.UType? type)
    {
        expression = null; type = null;
        if (!ScalarExpressions.IsCondition(tokens.Skip(1))) return false;
        int begin = 1;
        if (tokens.Length > begin && tokens[begin].Source.StartsWith("t_", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<PrimitiveType>(tokens[begin].Source[2..], true, out var primitive))
                throw new SyntaxException(0xBAD08C, "Invalid comparison type.");
            type = new(primitive);
            begin++;
        }
        expression = new(ScalarExpressions.ConditionFragments(ScalarExpressions.Parse(tokens[begin..])));
        return true;
    }

    private static string EmitConditionFragments(IReadOnlyList<IUbytecExpressionFragment> fragments,
        string falseLabel, CompilationScopes scopes, UType? type)
    {
        if (fragments.Count == 0)
            throw new SyntaxException(0xBAD08C, "Empty condition expression.");
        var output = new StringBuilder();
        foreach (var fragment in fragments)
        {
            if (fragment is ConditionExpressionFragment comparison)
            {
                output.AppendLine(EmitCondition(comparison, falseLabel, scopes, type));
                continue;
            }
            if (fragment is ScalarExpressionFragment scalar)
            {
                var labels = new Stack<(string Alternate, string End)>();
                ScalarExpressions.EmitPredicate(scalar, type,
                    name => scopes.ResolveSymbol(name).Type.Type,
                    value => output.AppendLine($"mov rax, {unchecked((long)value)}\n  push rax"),
                    name => output.AppendLine(FunctionCode.Load(scopes.ResolveSymbol(name)) + "\n  push rax"),
                    opcode =>
                    {
                        if (opcode == IF.OP)
                        {
                            var pair = (Alternate: NextLabel(scopes, "scalar_else"), End: NextLabel(scopes, "scalar_end"));
                            labels.Push(pair);
                            output.AppendLine($"pop rax\n  test rax, rax\n  je {pair.Alternate}");
                        }
                        else if (opcode == ELSE.OP)
                        {
                            var pair = labels.Peek();
                            output.AppendLine($"jmp {pair.End}\n{pair.Alternate}:");
                        }
                        else if (opcode == END.OP) output.AppendLine($"{labels.Pop().End}:");
                        else output.AppendLine(OpcodeFactory.Create(opcode, [], []).Compile(scopes));
                    });
                output.AppendLine($"pop rax\n  test rax, rax\n  je {falseLabel}");
                continue;
            }
            if (fragment is not DisjunctionExpressionFragment disjunction || disjunction.Alternatives.Length < 2)
                throw new SyntaxException(0xBAD08C, "Invalid logical expression fragment.");
            string success = NextLabel(scopes, "condition_true");
            for (int i = 0; i < disjunction.Alternatives.Length; i++)
            {
                bool last = i + 1 == disjunction.Alternatives.Length;
                string next = last ? falseLabel : NextLabel(scopes, "condition_next");
                output.Append(EmitConditionFragments(disjunction.Alternatives[i], next, scopes, type));
                if (!last)
                {
                    output.AppendLine($"  jmp {success}");
                    output.AppendLine($"{next}:");
                }
            }
            output.AppendLine($"{success}:");
        }
        return output.ToString();
    }

    private static string EmitCondition(ConditionExpressionFragment condition, string endLabel, CompilationScopes scopes, Ubytec.Language.Syntax.TypeSystem.Types.UType? type = null)
    {
        string Load(object? value, string register)
        {
            var source = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            if (source.StartsWith('@'))
                return FunctionCode.Load(scopes.ResolveSymbol(FunctionCode.Identifier(source))) +
                    (register == "rax" ? "" : "\n  mov " + register + ", rax");
            long literal = FunctionCode.InitialValue(new(Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64), value);
            return $"mov {register}, {literal}";
        }
        if (type?.Type == PrimitiveType.Default) type = null;
        bool unsigned = type?.Type.IsUnsigned() ?? false;
        var symbolTypes = new[] { condition.Left, condition.Right }
            .Select(x => Convert.ToString(x, CultureInfo.InvariantCulture) ?? "")
            .Where(x => x.StartsWith('@'))
            .Select(x => scopes.ResolveSymbol(FunctionCode.Identifier(x)).Type.Type)
            .Where(x => x.IsNumeric()).ToArray();
        if (type is null && symbolTypes.Length != 0)
        {
            if (symbolTypes.Select(x => x.IsUnsigned()).Distinct().Count() > 1)
                throw new SyntaxException(0xBAD08F, "Mixed signed/unsigned named conditions need an explicit comparison type.");
            unsigned = symbolTypes[0].IsUnsigned();
        }
        if (type is { } explicitType && !FunctionCode.IsCellType(explicitType))
            throw new SyntaxException(0xBAD090, "Conditional type is not supported by the scalar cell backend.");
        string jump = condition.Operand switch
        {
            "==" => "jne", "!=" => "je", "<" => unsigned ? "jae" : "jge", "<=" => unsigned ? "ja" : "jg", ">" => unsigned ? "jbe" : "jle", ">=" => unsigned ? "jb" : "jl",
            _ => throw new SyntaxException(0xBAD081, $"Invalid condition operator '{condition.Operand}'.")
        };
        // Load the right side first: named loads use RAX, so preserve it in RCX.
        return Load(condition.Right, "rcx") + "\n  " + Load(condition.Left, "rax") +
            $"\n  cmp rax, rcx\n  {jump} {endLabel}";
    }

    private static ScopeContext TransferTarget(CompilationScopes scopes, int? label, bool continuing)
    {
        foreach (var scope in scopes.All)
        {
            if (scope.DeclaredByKeyword is "func" or "action") break;
            bool valid = continuing ? scope.IsLoop : scope.IsLoop || scope.IsContractBlock || scope.DeclaredByKeyword is "switch" or "branch";
            if (valid && (label is null || scope.LabelIndex == label))
            {
                if (scope.DeclaredByKeyword == "branch") return scopes.All.SkipWhile(x => x != scope).Skip(1).First(x => x.DeclaredByKeyword == "switch");
                return scope;
            }
        }
        throw new SyntaxStackException(0xBAD082,
            $"{(continuing ? "CONTINUE" : "BREAK")} has no enclosing target{(label is null ? "" : $" with label {label}")}.");
    }
}
