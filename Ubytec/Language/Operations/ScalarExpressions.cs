using System.Text;
using System.Text.RegularExpressions;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Operations;

/// <summary>Shared scalar expression parsing and lowering for the native and indexed backends.</summary>
internal static class ScalarExpressions
{
    // TextMate may split an operator or @ reference into multiple scopes.
    // Rejoin the original adjacent token text, preserving columns and source provenance.
    private static readonly Regex Lexeme = new(@"\G\s*(?<value>" + ScalarLiterals.IntegerPattern + "|" + ScalarLiterals.CharacterPattern + @"|[A-Za-z_]\w*|<<<|>>>|<<|>>|==|!=|<=|>=|&&|\|\||\+\+|--|[(),.@\[\]+*/%&|!<>=^-])",
        RegexOptions.CultureInvariant);
    private readonly record struct Part(string Text, int Start, int End);

    // Ambiguous legacy immediates are resolved by the consuming instruction's
    // operand contract, not by separate operator lists in each parser.
    internal static bool RequiresExpression(IEnumerable<SyntaxToken> tokens, bool bareLiteral = false)
    {
        var body = tokens.ToArray();
        if (body.Length == 0) return false;
        if (body[0].Source.Equals("declassify", StringComparison.OrdinalIgnoreCase) ||
            body[0].Source is "new" or "construct" or "lend") return true;
        if (body.Any(t => t.Scopes.DataSource.Any(s => s.StartsWith("string.quoted.double.")))) return false;
        if (body.Any(t => t.Source.Any(ch => "@!=<>&|()+*/%^".Contains(ch)) ||
            t.Source.Contains("--") || t.Source.Contains("++") ||
            t.Source.IndexOf('-', 1) >= 0)) return true;
        if (body.Length > 2 && body.Any(t => t.Source is "+" or "-")) return true;
        if (body.Length == 2 && body[0].Source is "+" or "-" &&
            body[1].Source.Length > 0 && char.IsAsciiDigit(body[1].Source[0])) return bareLiteral;
        if (body.Any(t => t.Source is "true" or "false")) return bareLiteral;
        if (body.Length == 1 && Regex.IsMatch(body[0].Source, @"\A[A-Za-z_]\w*\z") &&
            !ScalarLiterals.IsInteger(body[0].Source)) return true;
        if (Regex.IsMatch(string.Join(" ", body.Select(t => t.Source)), @"\A[A-Za-z_]\w*\s*[.\[]")) return true;
        return bareLiteral && body.Length == 1 && body[0].Source.Length > 0 &&
            (char.IsAsciiDigit(body[0].Source[0]) || body[0].Source.StartsWith('-') ||
             ScalarLiterals.IsCharacter(body[0].Source));
    }

    internal static bool IsCondition(IEnumerable<SyntaxToken> tokens)
    {
        var body = tokens.ToArray();
        if (body.Length != 0 && body[0].Source.StartsWith("t_", StringComparison.OrdinalIgnoreCase))
            body = body[1..];
        return RequiresExpression(body, bareLiteral: true);
    }

    // TextMate tokens describe highlighting, not necessarily lexical atoms.
    // Isolate structural delimiters while retaining their source coordinates.
    internal static SyntaxToken[] SplitGroupingTokens(SyntaxToken[] tokens)
    {
        var result = new List<SyntaxToken>();
        foreach (var token in tokens)
        {
            int start = 0;
            for (int i = 0; i < token.Source.Length; i++)
            {
                if (token.Source[i] is not ('(' or ')' or ',')) continue;
                if (i > start)
                    result.Add(new SyntaxToken(token.Source[start..i], token.Line,
                        token.StartColumn + start, token.StartColumn + i, [.. token.Scopes.DataSource]));
                result.Add(new SyntaxToken(token.Source[i..(i + 1)], token.Line,
                    token.StartColumn + i, token.StartColumn + i + 1, [.. token.Scopes.DataSource]));
                start = i + 1;
            }
            if (start == 0) result.Add(token);
            else if (start < token.Source.Length)
                result.Add(new SyntaxToken(token.Source[start..], token.Line,
                    token.StartColumn + start, token.EndColumn, [.. token.Scopes.DataSource]));
        }
        return [.. result];
    }

    internal static ScalarExpressionFragment Parse(SyntaxToken[] tokens) =>
        ParseOperands(tokens, allowList: false)[0];

    // The expression parser itself owns comma boundaries, including commas
    // inside calls, index expressions and named authority delegation suffixes.
    internal static ScalarExpressionFragment[] ParseInlineOperands(SyntaxToken[] tokens) =>
        ParseOperands(tokens, allowList: true);

    private static ScalarExpressionFragment[] ParseOperands(SyntaxToken[] tokens, bool allowList)
    {
        if (tokens.Length == 0) throw Invalid("Empty scalar expression.");
        var source = new StringBuilder();
        var offsets = new (int Start, int End)[tokens.Length];
        int line = tokens[0].Line;
        int column = tokens[0].StartColumn;
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Line != line)
            {
                // A physical newline is whitespace, never lexical adjacency.
                source.Append(' ');
                line = token.Line;
                column = token.StartColumn;
            }
            int gap = token.StartColumn - column;
            if (gap > 0) source.Append(' ', gap);
            int start = source.Length;
            source.Append(token.Source);
            offsets[i] = (start, source.Length);
            column = token.StartColumn + token.Source.Length;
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
            parts.Add(new(value.Value,
                value.Index, value.Index + value.Length));
            position += match.Length;
            if (parts.Count > 512) throw Invalid("Scalar expression exceeds 512 lexical parts.");
        }
        int cursor = 0;
        string Peek() => cursor < parts.Count ? parts[cursor].Text : "";
        SyntaxToken[] Slice(int start, int end) => tokens.Where((_, i) =>
            offsets[i].End > parts[start].Start && offsets[i].Start < parts[end - 1].End).ToArray();
        ScalarExpressionFragment Node(string op, string? value, int start, params ScalarExpressionFragment[] children) =>
            new(op, value, children) { Tokens = Slice(start, cursor) };

        bool AuthorityName(string spelling) =>
            Regex.IsMatch(spelling, @"\A[A-Za-z_]\w*\z", RegexOptions.CultureInvariant) &&
            spelling is not ("using" or "declassify" or "lend" or "true" or "false");

        ScalarExpressionFragment ReadAuthority()
        {
            int start = cursor;
            if (!AuthorityName(Peek())) throw Invalid("Expected a named authority operand.");
            string name = FunctionCode.Identifier(parts[cursor++].Text);
            return Node("authority", name, start);
        }

        // The postfix spelling is deliberately contiguous. Whitespace
        // distinguishes an ordinary relational chain from authority syntax.
        // An authority is a separate AST category, not a scalar symbol.
        bool HasAuthoritySuffix() =>
            cursor > 0 && cursor + 2 < parts.Count &&
            parts[cursor].Text == "<" && AuthorityName(parts[cursor + 1].Text) &&
            parts[cursor + 2].Text == ">" &&
            parts[cursor - 1].End == parts[cursor].Start &&
            parts[cursor].End == parts[cursor + 1].Start &&
            parts[cursor + 1].End == parts[cursor + 2].Start;

        // Named binding is distinct from applying a capability to a designation.
        // Recognize a contiguous named binding list without consuming any
        // tokens. Commas here are not ordinary call argument separators.
        bool HasDelegationSuffix()
        {
            if (cursor == 0 || Peek() != "<" || parts[cursor - 1].End != parts[cursor].Start)
                return false;
            for (int i = cursor + 1; i + 3 < parts.Count;)
            {
                if (!AuthorityName(parts[i].Text) || parts[i + 1].Text != "=" ||
                    !AuthorityName(parts[i + 2].Text))
                    return false;
                int end = i + 3;
                if (parts[end].Text == ".")
                {
                    if (end + 2 >= parts.Count || !AuthorityName(parts[end + 1].Text))
                        return false;
                    end += 2;
                }
                if (!Enumerable.Range(i - 1, end - i + 1).All(j => parts[j].End == parts[j + 1].Start))
                    return false;
                if (parts[end].Text == ">") return true;
                if (parts[end].Text != ",") return false;
                i = end + 1;
            }
            return false;
        }

        ScalarExpressionFragment[] ReadArguments(string name, int depth)
        {
            if (Peek() != "(") throw Invalid($"Expected argument list for '{name}'.");
            cursor++;
            var arguments = new List<ScalarExpressionFragment>();
            if (Peek() != ")")
            {
                while (true)
                {
                    arguments.Add(Read(0, depth + 1));
                    if (Peek() != ",") break;
                    cursor++;
                }
            }
            if (Peek() != ")") throw Invalid($"Unclosed argument list for '{name}'.");
            cursor++;
            return [.. arguments];
        }

        ScalarExpressionFragment Read(int minimum, int depth)
        {
            if (depth > 128 || cursor >= parts.Count) throw Invalid("Missing or excessively nested operand.");
            int start = cursor;
            string first = parts[cursor++].Text;
            ScalarExpressionFragment left;
            if (first == "(")
            {
                left = Read(0, depth + 1);
                if (Peek() != ")") throw Invalid("Unclosed expression group.");
                cursor++;
            }
            else if (first.Equals("declassify", StringComparison.OrdinalIgnoreCase))
            {
                var subject = Read(0, depth + 1);
                if (!Peek().Equals("using", StringComparison.OrdinalIgnoreCase))
                    throw Invalid("DECLASSIFY requires 'using' and a named release authority.");
                cursor++;
                left = Node("declassify", null, start, subject, ReadAuthority());
            }
            else if (first == "capability_active" && Peek() == "(")
            {
                cursor++;
                var authority = ReadAuthority();
                if (Peek() != ")") throw Invalid("Expected capability_active(name).");
                cursor++;
                left = Node("capability-active", null, start, authority);
            }
            else if (first == "this")
            {
                left = Node("this", null, start);
            }
            else if (first == "lend")
            {
                var subject = Read(0, depth + 1);
                if (Peek() != "using")
                    throw Invalid("LEND requires 'using' and a named loan authority.");
                cursor++;
                left = Node("lend", null, start, subject, ReadAuthority());
            }
            else if (first is "new" or "construct")
            {
                if (!Regex.IsMatch(Peek(), @"\A[A-Za-z_]\w*\z", RegexOptions.CultureInvariant) ||
                    Peek() is "new" or "true" or "false")
                    throw Invalid("NEW requires a nominal type name.");
                string name = FunctionCode.Identifier(parts[cursor++].Text);
                var arguments = ReadArguments(name, depth);
                left = Node(first, name, start, arguments);
            }
            else if (first == "@")
            {
                // Member/index selectors bind tighter than evaluation, which
                // binds tighter than postfix mutation and arithmetic.
                left = Node("evaluate", null, start, Read(EvaluationPrecedence, depth + 1));
            }
            else if (first is "+" or "-" or "!" or "++" or "--")
            {
                var operand = Read(PrefixPrecedence, depth + 1);
                // Preserve the legacy representation of signed decimal literals.
                left = first == "-" && operand.Operator == "value" &&
                    operand.Value is { } v && ScalarLiterals.IsInteger(v) && !v.StartsWith('-') && !v.StartsWith('+')
                    ? Node("value", "-" + v, start)
                    : Node(first switch { "+" => "positive", "-" => "negative", "++" => "pre++", "--" => "pre--", _ => "!" }, null, start, operand);
            }
            else if (ScalarLiterals.IsBoolean(first) ||
                ScalarLiterals.IsInteger(first) || ScalarLiterals.IsCharacter(first))
            {
                left = Node("value", first, start);
            }
            else if (char.IsAsciiLetter(first[0]) || first[0] == '_')
            {
                string name = FunctionCode.Identifier(first);
                if (Peek() != "(")
                    left = Node("symbol", name, start);
                else
                    left = Node("call", name, start, ReadArguments(name, depth));
            }
            else throw Invalid($"Unexpected scalar operand '{first}'.");

            while (true)
            {
                // Selectors compose with any primary or preceding selector.
                if (Peek() == ".")
                {
                    cursor++;
                    if (cursor == parts.Count || parts[cursor].Text.StartsWith('@'))
                        throw Invalid("Expected member name after '.'.");
                    string member = FunctionCode.Identifier(parts[cursor++].Text);
                    left = Peek() == "("
                        ? Node("method-call", member, start, [left, .. ReadArguments(member, depth)])
                        : Node("member", member, start, left);
                    continue;
                }
                if (Peek() == "[")
                {
                    cursor++;
                    var index = Read(0, depth + 1);
                    if (Peek() != "]") throw Invalid("Unclosed index expression.");
                    cursor++;
                    left = Node("index", null, start, left, index);
                    continue;
                }
                if (minimum <= PrefixPrecedence && left.Operator is ("call" or "method-call") && HasDelegationSuffix())
                {
                    cursor++;
                    var operands = new List<ScalarExpressionFragment> { left };
                    do
                    {
                        operands.Add(ReadAuthority()); // destination
                        cursor++; // =
                        int sourceStart = cursor;
                        var source = ReadAuthority();
                        if (Peek() == ".")
                        {
                            cursor++;
                            string limit = parts[cursor++].Text;
                            if (limit is not ("read" or "write" or "readwrite"))
                                throw Invalid("Unknown capability attenuation.");
                            source = Node("authority-attenuation", limit, sourceStart, source);
                        }
                        operands.Add(source);
                    }
                    while (parts[cursor++].Text == ",");
                    left = Node("delegate-call", null, start, [.. operands]);
                    continue;
                }
                if (minimum <= PrefixPrecedence &&
                    (left.Operator is "evaluate" or "authority-apply" or "call" or "method-call" or
                        "this" or "symbol" or "member" or "index" || first == "(") &&
                    HasAuthoritySuffix())
                {
                    cursor++;
                    var authority = ReadAuthority();
                    cursor++; // exact closing '>' already recognized
                    left = Node("authority-apply", null, start, left, authority);
                    continue;
                }
                if (Peek() is "++" or "--")
                {
                    if (minimum > PrefixPrecedence) break;
                    string postfix = parts[cursor++].Text;
                    left = Node("post" + postfix, null, start, left);
                    continue;
                }
                if (Precedence(Peek()) is not int precedence || precedence < minimum) break;
                string op = parts[cursor++].Text;
                var right = Read(op is "=" or "^" ? precedence : precedence + 1, depth + 1);
                left = Node(op, null, start, left, right);
            }
            return left;
        }

        var roots = new List<ScalarExpressionFragment> { Read(0, 0) };
        while (allowList && Peek() == ",")
        {
            cursor++;
            roots.Add(Read(0, 0));
        }
        if (cursor != parts.Count) throw Invalid($"Unexpected scalar operator '{Peek()}'.");
        void ValidateLiterals(ScalarExpressionFragment node)
        {
            if (node.Operator == "value" && node.Value is { } value)
                _ = ScalarLiterals.Cell(value);
            foreach (var child in node.Operands) ValidateLiterals(child);
        }
        foreach (var root in roots) ValidateLiterals(root);
        return [.. roots];
    }

    // Bitwise OR is eager and binds below AND, but above logical AND.
    // Preserve all existing relative precedences, including exponentiation.
    private const int PrefixPrecedence = 11;
    private const int EvaluationPrecedence = PrefixPrecedence + 1;
    private static int? Precedence(string op) => op switch
    {
        "=" => 0, "||" => 1, "&&" => 2, "|" => 3, "&" => 4, "==" or "!=" => 5,
        "<" or "<=" or ">" or ">=" => 6,
        "<<" or ">>" or "<<<" or ">>>" => 7,
        "+" or "-" => 8, "*" or "/" or "%" => 9, "^" => 10, _ => null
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
            node.Operands.Length == 2 &&
            LegacyConditionOperand(node.Operands[0]) is { } left &&
            LegacyConditionOperand(node.Operands[1]) is { } right)
            return [new ConditionExpressionFragment(left, node.Operator, right)
                { Tokens = node.Tokens }];
        return [node];
    }

    // Existing optimized simple condition IR has a narrower scalar contract.
    // Project only direct evaluation of a named binding, never indirect evaluation.
    private static string? LegacyConditionOperand(ScalarExpressionFragment node)
    {
        if (node.Operator == "value" && node.Value is { } value &&
            ScalarLiterals.ExplicitIntegerType(value) is null) return value;
        if (node.Operator == "evaluate" && node.Operands.Length == 1 &&
            node.Operands[0] is { Operator: "symbol", Value: { } name })
            return "@" + name;
        return null;
    }

    internal static IEnumerable<string> References(ScalarExpressionFragment node)
    {
        if (EntityDesignation.TryRoot(node, out string rootName, out _))
            yield return rootName;
        foreach (var child in node.Operands)
            foreach (string name in References(child))
                yield return name;
    }

    // Authority dependencies occupy a separate namespace; ordinary binding
    // discovery must never silently turn a capability into a value.
    internal static IEnumerable<string> AuthorityReferences(ScalarExpressionFragment node)
    {
        if (node is { Operator: "authority", Value: { } name, Operands.Length: 0 })
            yield return name;
        foreach (var child in node.Operands)
            foreach (var reference in AuthorityReferences(child))
                yield return reference;
    }

    internal static bool IsMutation(ScalarExpressionFragment node) =>
        node.Operator is "=" or "pre++" or "pre--" or "post++" or "post--";

    internal static void EmitValue(ScalarExpressionFragment root, UType? type,
        Func<string, PrimitiveType> bindingType, Action<ulong> push, Action<string> load,
        Action<string> store, Action<byte> emit, bool predicate = false,
        Func<string, (int Arity, UType Result)>? resolveCall = null, Action<string>? call = null,
        Func<ScalarExpressionFragment, Action<ScalarExpressionFragment>, ScalarPlace>? resolveAggregate = null,
        Func<string, Ubytec.Language.Syntax.TypeSystem.StaticStorageLayout?>? resolveIdentityLayout = null)
    {
        // Fail before emitting any part of the expression: backends must
        // explicitly admit and resolve authority operands, never lower them
        // as arithmetic or a numeric capability index.
        static void RequireScalarOnly(ScalarExpressionFragment node)
        {
            if (node.Operator is "new" or "construct" or "method-call" or "this")
                throw Invalid("Nominal construction requires an admitted aggregate execution profile.");
            if (node.Operator is "declassify" or "authority-apply" or "authority" or "authority-attenuation" or "lend" or "delegate-call" or "capability-declaration" or "capability-kind" or "capability-active" or "capability-surrender")
                throw Invalid("Authority expressions require a capability-aware execution profile.");
            foreach (var child in node.Operands) RequireScalarOnly(child);
        }
        RequireScalarOnly(root);
        if (type?.Type == PrimitiveType.Default) type = null;
        if (type is { } selected && !FunctionCode.IsCellType(selected))
            throw Invalid("Scalar expression requires an integer cell type.");
        (int Arity, UType Result) Signature(string name) =>
            resolveCall?.Invoke(name) ?? throw Invalid($"Callable '{name}' has no expression resolution context.");
        IEnumerable<PrimitiveType> ValueTypes(ScalarExpressionFragment node)
        {
            // A call's value type is its result, not the types of its arguments.
            if (node.Operator == "call" && node.Value is { } name)
            {
                yield return Signature(name).Result.Type;
                yield break;
            }
            if (IsIdentityEquality(node, out _, out _))
            {
                yield return PrimitiveType.Bool;
                yield break;
            }
            if (IsMutation(node))
            {
                yield return ResolvePlace(node.Operands[0]).Type.Type;
                yield break;
            }
            if (EntityDesignation.TryResolve(node, out var designation))
            {
                if (!designation.Evaluated) throw Invalid("A designation is not a scalar value; use '@' to evaluate it.");
                yield return ResolvePlace(node).Type.Type;
                yield break;
            }
            if (node.Operator == "value" && node.Value is { } v &&
                ScalarLiterals.ExplicitIntegerType(v) is { } explicitLiteralType)
                yield return explicitLiteralType;
            foreach (var child in node.Operands)
                foreach (var operandType in ValueTypes(child))
                    yield return operandType;
        }
        bool Unsigned(ScalarExpressionFragment node)
        {
            if (type is { } explicitType) return explicitType.Type.IsUnsigned();
            var types = ValueTypes(node).Where(t => t.IsNumeric()).ToArray();
            if (types.Any(t => t.IsUnsigned()) && types.Any(t => t.IsSigned()))
                throw Invalid("Mixed signed/unsigned operands require an explicit comparison type.");
            return types.Any(t => t.IsUnsigned());
        }
        void Normalize() { push(0); emit(ComparisonOperations.NEQ.OP); }
        ScalarPlace ResolvePlace(ScalarExpressionFragment node)
        {
            if (!EntityDesignation.TryResolve(node, out var designation))
                throw Invalid("Expression requires an addressable scalar location.");
            if (designation.Path.Operator is "member" or "index")
            {
                var place = resolveAggregate?.Invoke(designation.Path, Value)
                    ?? throw Invalid("Aggregate access requires an executable aggregate layout.");
                if (!FunctionCode.IsCellType(place.Type))
                    throw Invalid("Location requires a scalar cell type.");
                return place;
            }
            string name = designation.RootName;
            var primitive = bindingType(name);
            if (!FunctionCode.IsCellType(new UType(primitive)))
                throw Invalid("Location requires a scalar binding.");
            return ScalarPlace.Frame(new UType(primitive), () => load(name), () => store(name));
        }
        void Power()
        {
            // (base exponent -- result); exponent is a UInt64 cell. Keep
            // base, exponent, accumulator on the evaluation stack.
            push(1);
            emit(LOOP.OP);
            emit(StackOperations.OVER.OP);
            push(0);
            emit(ComparisonOperations.EQ.OP);
            emit(IF.OP);
            emit(BREAK.OP);
            emit(ELSE.OP);
            emit(END.OP);
            emit(StackOperations.OVER.OP);
            push(1);
            emit(BitwiseOperations.AND.OP);
            emit(IF.OP);
            // b e a -> e a b -> e a b b -> e b b a -> e b ab -> b ab e -> b e ab
            emit(StackOperations.ROT.OP);
            emit(StackOperations.DUP.OP);
            emit(StackOperations.ROT.OP);
            emit(ArithmeticOperations.MUL.OP);
            emit(StackOperations.ROT.OP);
            emit(StackOperations.SWAP.OP);
            emit(ELSE.OP);
            emit(END.OP);
            // b e a -> e a b -> e a b*b -> a b*b e -> a b*b (e>>1) -> b*b (e>>1) a
            emit(StackOperations.ROT.OP);
            emit(StackOperations.DUP.OP);
            emit(ArithmeticOperations.MUL.OP);
            emit(StackOperations.ROT.OP);
            push(1);
            emit(BitwiseOperations.LSHR.OP);
            emit(StackOperations.ROT.OP);
            emit(END.OP);
            emit(StackOperations.NIP.OP);
            emit(StackOperations.NIP.OP);
        }
        void ReadPlace(ScalarExpressionFragment node)
        {
            var place = ResolvePlace(node);
            place.Prepare();
            place.Read(false);
        }
        bool IsIdentityEquality(ScalarExpressionFragment node, out EntityDesignation left, out EntityDesignation right)
        {
            left = right = null!;
            if (node.Operator is not ("==" or "!=") || node.Operands.Length != 2) return false;
            bool l = EntityDesignation.TryResolve(node.Operands[0], out left) && !left.Evaluated;
            bool r = EntityDesignation.TryResolve(node.Operands[1], out right) && !right.Evaluated;
            return EntityOperandContract.Compare(
                l ? EntityOperandKind.Designation : EntityOperandKind.Value,
                r ? EntityOperandKind.Designation : EntityOperandKind.Value) == EntityOperandKind.Designation;
        }
        void Value(ScalarExpressionFragment node)
        {
            if (IsIdentityEquality(node, out var left, out var right))
            {
                StaticDesignationIdentity.Emit(left, right, node.Operator == "==", name =>
                {
                    if (resolveIdentityLayout is not null) return resolveIdentityLayout(name);
                    _ = bindingType(name);
                    return null;
                }, Value, push, emit);
                return;
            }
            if (EntityDesignation.TryResolve(node, out var designation))
            {
                if (!designation.Evaluated)
                    throw Invalid("A designation is not a scalar value; use '@' to evaluate it.");
                ReadPlace(node);
                return;
            }
            if (node.Operator == "value")
            {
                if (node.Operands.Length != 0 || node.Value is not { } v) throw Invalid("Invalid scalar leaf.");
                push(unchecked((ulong)FunctionCode.InitialValue(new UType(PrimitiveType.Int64), v)));
                return;
            }
            if (node.Operator == "evaluate")
                throw Invalid("Evaluation requires a designation-valued operand; indirect reference execution is not supported by the scalar backend.");
            if (node.Operator is "member" or "index" or "symbol")
                throw Invalid("Unsupported designation path.");
            if (node.Operator == "call")
            {
                if (node.Value is not { } rawName) throw Invalid("Missing expression callable name.");
                string name = FunctionCode.Identifier(rawName);
                var signature = Signature(name);
                if (node.Operands.Length != signature.Arity)
                    throw Invalid($"CALL '{name}' expects {signature.Arity} arguments.");
                if (!FunctionCode.IsCellType(signature.Result))
                    throw Invalid($"CALL '{name}' does not return a scalar value.");
                foreach (var argument in node.Operands) Value(argument);
                (call ?? throw Invalid("Missing expression call emitter."))(name);
                return;
            }
            if (IsMutation(node))
            {
                if (node.Operands.Length != (node.Operator == "=" ? 2 : 1))
                    throw Invalid("Invalid mutation arity.");
                if (!EntityDesignation.TryResolve(node.Operands[0], out var target) || target.Evaluated)
                    throw Invalid("Mutation requires an unevaluated designation; remove '@' from the target.");
                var place = ResolvePlace(target.Path);
                if (node.Operator != "=" && place.Type.Type == PrimitiveType.Bool)
                    throw Invalid("Increment/decrement requires a numeric binding.");
                place.Prepare();
                if (node.Operator == "=")
                {
                    Value(node.Operands[1]);
                    place.Write(false);
                }
                else
                {
                    bool postfix = node.Operator.StartsWith("post", StringComparison.Ordinal);
                    place.Read(true);
                    if (postfix) emit(StackOperations.DUP.OP);
                    emit(node.Operator.EndsWith("++", StringComparison.Ordinal)
                        ? ArithmeticOperations.INC.OP : ArithmeticOperations.DEC.OP);
                    place.Write(postfix);
                }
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
            if (node.Operator == "^") { Power(); return; }
            emit(BinaryOpcode(node.Operator, () => Unsigned(node)));
        }
        Value(root);
        if (predicate) Normalize();
    }

    internal static byte BinaryOpcode(string operation, Func<bool> unsigned) =>
        operation switch
            {
                "+" => ArithmeticOperations.ADD.OP, "-" => ArithmeticOperations.SUB.OP,
                "*" => ArithmeticOperations.MUL.OP,
                "/" => unsigned() ? ArithmeticOperations.UDIV.OP : ArithmeticOperations.DIV.OP,
                "%" => unsigned() ? ArithmeticOperations.UMOD.OP : ArithmeticOperations.MOD.OP,
                "&" => BitwiseOperations.AND.OP,
                "|" => BitwiseOperations.OR.OP,
                "<<" or "<<<" => BitwiseOperations.SHL.OP,
                ">>" => BitwiseOperations.SHR.OP, ">>>" => BitwiseOperations.LSHR.OP,
                "==" => ComparisonOperations.EQ.OP, "!=" => ComparisonOperations.NEQ.OP,
                "<" => unsigned() ? ComparisonOperations.ULT.OP : ComparisonOperations.LT.OP,
                "<=" => unsigned() ? ComparisonOperations.ULE.OP : ComparisonOperations.LE.OP,
                ">" => unsigned() ? ComparisonOperations.UGT.OP : ComparisonOperations.GT.OP,
                ">=" => unsigned() ? ComparisonOperations.UGE.OP : ComparisonOperations.GE.OP,
                _ => throw Invalid($"Unsupported scalar operator '{operation}'.")
        };

    internal static string CompileNative(ScalarExpressionFragment scalar, UType? type,
        CompilationScopes scopes, bool predicate = false,
        Func<string, NativeStorageRoot>? resolveStorage = null)
    {
        var output = new StringBuilder();
        var labels = new Stack<(bool Loop, string Start, string End)>();
        void Push(ulong value) => output.AppendLine($"mov rax, 0x{value:X16}\n  push rax");
        void Emit(byte opcode)
        {
                if (opcode == IF.OP || opcode == LOOP.OP)
                {
                    bool loop = opcode == LOOP.OP;
                    var pair = (Loop: loop, Start: scopes.NextLabel(loop ? "scalar_loop" : "scalar_else"),
                        End: scopes.NextLabel("scalar_end"));
                    labels.Push(pair);
                    output.AppendLine(loop ? $"{pair.Start}:" : $"pop rax\n  test rax, rax\n  je {pair.Start}");
                }
                else if (opcode == ELSE.OP)
                {
                    var pair = labels.Peek();
                    output.AppendLine($"jmp {pair.End}\n{pair.Start}:");
                }
                else if (opcode == BREAK.OP)
                    output.AppendLine($"jmp {labels.First(pair => pair.Loop).End}");
                else if (opcode == END.OP)
                {
                    var pair = labels.Pop();
                    if (pair.Loop) output.AppendLine($"jmp {pair.Start}");
                    output.AppendLine($"{pair.End}:");
                }
                else output.AppendLine(OpcodeFactory.Create(opcode, [], []).Compile(scopes));
        }
        var storage = new StaticPlaceResolver(name =>
        {
            var root = resolveStorage is null ? scopes.ResolveSymbol(name).StorageRoot() : resolveStorage(name);
            return new(root.Layout, () => output.AppendLine(root.AddressCode), root.ReadOnly);
        }, Push, Emit,
            primitive => output.AppendLine(new MemoryOperations.LOAD(AccessType: primitive).Compile(scopes)),
            primitive => output.AppendLine(new MemoryOperations.STORE(AccessType: primitive).Compile(scopes)));
        EmitValue(scalar, type, name => FunctionCode.BindingCellType(scopes.ResolveSymbol(name)), Push,
            name => output.AppendLine(FunctionCode.Load(scopes.ResolveSymbol(name)) + "\n  push rax"),
            name => output.AppendLine(FunctionCode.Store(scopes.ResolveSymbol(name))),
            Emit, predicate,
            name =>
            {
                var target = scopes.ResolveCallable(name);
                return (target.ArgumentCount, target.ReturnType);
            },
            name => output.AppendLine(new FunctionOperations.CALL(name).Compile(scopes)),
            storage.Resolve,
            resolveStorage is null ? name =>
            {
                var binding = scopes.ResolveSymbol(name);
                if (binding.Region is null) _ = FunctionCode.BindingCellType(binding);
                return binding.Region;
            } : null);
        return output.ToString();
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
