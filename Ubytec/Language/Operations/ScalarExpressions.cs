using System.Text;
using System.Text.RegularExpressions;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Operations;

/// <summary>Shared scalar expression parsing and lowering for the native and indexed backends.</summary>
internal static class ScalarExpressions
{
    // TextMate may split an operator or @ reference into multiple scopes.
    // Rejoin the original adjacent token text, preserving columns and source provenance.
    private static readonly Regex Lexeme = new(@"\G\s*(?<value>@\s*[A-Za-z_]\w*|0[xX][0-9a-fA-F]+|0[bB][01]+|\d+|true\b|false\b|<<<|>>>|<<|>>|==|!=|<=|>=|&&|\|\||\+\+|--|[()+*/%&!<>-])",
        RegexOptions.CultureInvariant);
    private readonly record struct Part(string Text, int Start, int End);

    internal static bool IsCondition(IEnumerable<SyntaxToken> tokens)
    {
        var body = tokens.ToArray();
        if (body.Length != 0 && body[0].Source.StartsWith("t_", StringComparison.OrdinalIgnoreCase))
            body = body[1..];
        return body.Any(t => t.Source.StartsWith('@') || t.Source is "true" or "false" ||
            t.Source.Any(ch => "@!=<>&|()+*/%-".Contains(ch))) ||
            (body.Length == 1 && body[0].Source.Length != 0 && char.IsAsciiDigit(body[0].Source[0]));
    }

    internal static ScalarExpressionFragment Parse(SyntaxToken[] tokens)
    {
        if (tokens.Length == 0) throw Invalid("Empty scalar expression.");
        int origin = tokens[0].StartColumn;
        var source = new StringBuilder();
        foreach (var token in tokens)
        {
            int gap = token.StartColumn - origin - source.Length;
            if (gap > 0) source.Append(' ', gap);
            source.Append(token.Source);
        }
        string text = source.ToString();
        var parts = new List<Part>();
        int position = 0;
        while (position < text.Length)
        {
            if (string.IsNullOrWhiteSpace(text[position..])) break;
            var match = Lexeme.Match(text, position);
            if (!match.Success || match.Index != position)
                throw Invalid($"Unsupported scalar expression near '{text[position..]}'.");
            var value = match.Groups["value"];
            parts.Add(new(value.Value.Replace(" ", "").Replace("\t", ""), value.Index, value.Index + value.Length));
            position += match.Length;
            if (parts.Count > 512) throw Invalid("Scalar expression exceeds 512 lexical parts.");
        }
        int cursor = 0;
        string Peek() => cursor < parts.Count ? parts[cursor].Text : "";
        SyntaxToken[] Slice(int start, int end) => tokens.Where(t =>
            t.EndColumn > origin + parts[start].Start && t.StartColumn < origin + parts[end - 1].End).ToArray();
        ScalarExpressionFragment Node(string op, string? value, int start, params ScalarExpressionFragment[] children) =>
            new(op, value, children) { Tokens = Slice(start, cursor) };

        ScalarExpressionFragment Read(int minimum, int depth)
        {
            if (depth > 128 || cursor >= parts.Count) throw Invalid("Missing or excessively nested operand.");
            int start = cursor;
            string first = parts[cursor++].Text;
            ScalarExpressionFragment left;
            if (first == "(")
            {
                left = Read(1, depth + 1);
                if (Peek() != ")") throw Invalid("Unclosed expression group.");
                cursor++;
            }
            else if (first is "+" or "-" or "!")
            {
                var operand = Read(9, depth + 1);
                // Preserve the legacy representation of signed decimal literals.
                left = first == "-" && operand.Operator == "value" &&
                    operand.Value is { } v && v.All(char.IsAsciiDigit)
                    ? Node("value", "-" + v, start)
                    : Node(first == "+" ? "positive" : first == "-" ? "negative" : "!", null, start, operand);
            }
            else if (first.StartsWith('@') || first is "true" or "false" || char.IsAsciiDigit(first[0]))
            {
                if (!first.StartsWith('@')) _ = FunctionCode.InitialValue(new UType(PrimitiveType.Int64), first);
                left = Node("value", first, start);
            }
            else throw Invalid($"Unexpected scalar operand '{first}'.");

            while (Precedence(Peek()) is int precedence && precedence >= minimum)
            {
                string op = parts[cursor++].Text;
                var right = Read(precedence + 1, depth + 1);
                left = Node(op, null, start, left, right);
            }
            return left;
        }

        var root = Read(1, 0);
        if (cursor != parts.Count) throw Invalid($"Unexpected scalar operator '{Peek()}'.");
        return root;
    }

    private static int? Precedence(string op) => op switch
    {
        "||" => 1, "&&" => 2, "&" => 3, "==" or "!=" => 4,
        "<" or "<=" or ">" or ">=" => 5,
        "<<" or ">>" or "<<<" or ">>>" => 6,
        "+" or "-" => 7, "*" or "/" or "%" => 8, _ => null
    };

    // Preserve the original comparison/AND/OR fragment shape for existing
    // consumers and optimizations; only richer scalar subtrees need new nodes.
    internal static IUbytecExpressionFragment[] ConditionFragments(ScalarExpressionFragment node)
    {
        if (node.Operator == "&&")
            return [.. ConditionFragments(node.Operands[0]), .. ConditionFragments(node.Operands[1])];
        if (node.Operator == "||")
            return [new DisjunctionExpressionFragment(
                [ConditionFragments(node.Operands[0]), ConditionFragments(node.Operands[1])]) { Tokens = node.Tokens }];
        if (node.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=" &&
            node.Operands.All(x => x.Operator == "value"))
            return [new ConditionExpressionFragment(node.Operands[0].Value, node.Operator, node.Operands[1].Value)
                { Tokens = node.Tokens }];
        return [node];
    }

    internal static IEnumerable<string> References(ScalarExpressionFragment node)
    {
        if (node.Operator == "value" && node.Value is { } v && v.StartsWith('@'))
            yield return FunctionCode.Identifier(v);
        foreach (var child in node.Operands)
            foreach (string name in References(child))
                yield return name;
    }

    internal static void EmitPredicate(ScalarExpressionFragment root, UType? type,
        Func<string, PrimitiveType> bindingType, Action<ulong> push, Action<string> load, Action<byte> emit)
    {
        if (type?.Type == PrimitiveType.Default) type = null;
        if (type is { } selected && !FunctionCode.IsCellType(selected))
            throw Invalid("Scalar expression requires an integer cell type.");
        bool Unsigned(ScalarExpressionFragment node)
        {
            if (type is { } explicitType) return explicitType.Type.IsUnsigned();
            var types = References(node).Select(bindingType).Where(t => t.IsNumeric()).ToArray();
            if (types.Any(t => t.IsUnsigned()) && types.Any(t => t.IsSigned()))
                throw Invalid("Mixed signed/unsigned operands require an explicit comparison type.");
            return types.Any(t => t.IsUnsigned());
        }
        void Normalize() { push(0); emit(ComparisonOperations.NEQ.OP); }
        void Value(ScalarExpressionFragment node)
        {
            if (node.Operator == "value")
            {
                if (node.Operands.Length != 0 || node.Value is not { } v) throw Invalid("Invalid scalar leaf.");
                if (v.StartsWith('@')) load(FunctionCode.Identifier(v));
                else push(unchecked((ulong)FunctionCode.InitialValue(new UType(PrimitiveType.Int64), v)));
                return;
            }
            if (node.Operator is "positive" or "negative" or "!")
            {
                if (node.Operands.Length != 1) throw Invalid("Invalid unary expression.");
                Value(node.Operands[0]);
                if (node.Operator == "negative") emit(ArithmeticOperations.NEG.OP);
                if (node.Operator == "!") { push(0); emit(ComparisonOperations.EQ.OP); }
                return;
            }
            if (node.Operands.Length != 2) throw Invalid("Invalid binary expression.");
            Value(node.Operands[0]);
            if (node.Operator is "&&" or "||")
            {
                emit(IF.OP);
                if (node.Operator == "||") push(1);
                else { Value(node.Operands[1]); Normalize(); }
                emit(ELSE.OP);
                if (node.Operator == "&&") push(0);
                else { Value(node.Operands[1]); Normalize(); }
                emit(END.OP);
                return;
            }
            Value(node.Operands[1]);
            emit(node.Operator switch
            {
                "+" => ArithmeticOperations.ADD.OP, "-" => ArithmeticOperations.SUB.OP,
                "*" => ArithmeticOperations.MUL.OP,
                "/" => Unsigned(node) ? ArithmeticOperations.UDIV.OP : ArithmeticOperations.DIV.OP,
                "%" => Unsigned(node) ? ArithmeticOperations.UMOD.OP : ArithmeticOperations.MOD.OP,
                "&" => BitwiseOperations.AND.OP,
                "<<" or "<<<" => BitwiseOperations.SHL.OP,
                ">>" => BitwiseOperations.SHR.OP, ">>>" => BitwiseOperations.LSHR.OP,
                "==" => ComparisonOperations.EQ.OP, "!=" => ComparisonOperations.NEQ.OP,
                "<" => Unsigned(node) ? ComparisonOperations.ULT.OP : ComparisonOperations.LT.OP,
                "<=" => Unsigned(node) ? ComparisonOperations.ULE.OP : ComparisonOperations.LE.OP,
                ">" => Unsigned(node) ? ComparisonOperations.UGT.OP : ComparisonOperations.GT.OP,
                ">=" => Unsigned(node) ? ComparisonOperations.UGE.OP : ComparisonOperations.GE.OP,
                _ => throw Invalid($"Unsupported scalar operator '{node.Operator}'.")
            });
        }
        Value(root);
        Normalize();
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
