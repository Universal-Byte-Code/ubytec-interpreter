using NJsonSchema;
using System.Numerics;
using System.Text;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using static Ubytec.Language.Operations.ArithmeticOperations;
using static Ubytec.Language.Operations.BitwiseOperations;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Operations.StackOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.AST
{
    /// <summary>
    /// Provides methods to parse Ubytec source tokens into low-level opcodes,
    /// build a hierarchical abstract syntax tree (<see cref="SyntaxTree"/>),
    /// and emit NASM assembly code from that tree.
    /// </summary>
    /// <remarks>
    /// The <see cref="ASTCompiler"/> is split across partial definitions:
    /// - Parsing and opcode generation (<see cref="Parse(SyntaxToken[])"/>).
    /// - Syntax tree construction (<see cref="CompileSyntax"/>).
    /// - Assembly code emission (<see cref="CompileAST(SyntaxTree)"/>).
    /// Errors encountered during tree construction are captured in <see cref="CompileSyntaxError"/> records.
    /// </remarks>
    public static partial class ASTCompiler
    {
        /// <summary>
        /// Maps each opcode name to its corresponding byte value for instruction encoding.
        /// </summary>
        /// <remarks>
        /// The keys are the string names of the operations (e.g., <c>nameof(TRAP)</c>, <c>"EQ"</c>),
        /// and the values are the byte codes used in the Ubytec instruction set.
        /// </remarks>
        /// <summary>
        /// Parses a sequence of <see cref="SyntaxToken"/> instances into low-level <see cref="IOpCode"/> instructions.
        /// <para>Tokenizes logical statements, builds opcodes, and manages nested block structures
        /// (e.g., BLOCK, IF, ELSE, LOOP, WHILE, SWITCH) using a stack-based approach.</para>
        /// </summary>
        /// <param name="code">
        /// An array of <see cref="SyntaxToken"/> objects containing the lexical tokens for each source line.
        /// </param>
        /// <returns>
        /// An array of <see cref="IOpCode"/> representing the parsed instructions,
        /// with block contexts correctly nested.
        /// </returns>
        public static IOpCode[] Parse(SyntaxToken[] code) => Parse(code, null, requireStatementTerminators: true);

        internal static IOpCode[] Parse(SyntaxToken[] code, Func<string, Guid>? nominalResolver, bool requireStatementTerminators = true, Action<SyntaxToken>? missingTerminator = null)
        {
            List<IOpCode> opCodes = [];

            // Holds the currently 'open' blocks or conditional structures
            Stack<IBlockOpCode> blockStack = new();

            foreach (var currLine in ReadStatements(code, requireStatementTerminators, missingTerminator))
            {
                var currToken = currLine[0];
                IBlockOpCode? currentBlock = blockStack.Count > 0 ? blockStack.Peek() : null;

                // Preserve PUSH's legacy literal/byte-list syntax. Rich expressions
                // use the same parser as IF/WHILE and retain the source fragment.
                // Resolve the instruction head before choosing any core-only source form.
                // A qualified spelling never falls back to an unrelated visible mnemonic.
                string spelling = currToken.Source;
                int separator = spelling.IndexOf("::", StringComparison.Ordinal);
                OpcodeId opcodeId;
                bool resolved;
                if (separator >= 0)
                {
                    string opcodeNamespace = spelling[..separator];
                    string mnemonic = spelling[(separator + 2)..];
                    resolved = OpcodeFactory.TryResolveMnemonic(opcodeNamespace, mnemonic, out opcodeId);
                    if (!resolved)
                        throw new SyntaxException(0xBAD08C, $"Unknown qualified instruction '{spelling}'.");
                    if (opcodeId.IsCore)
                    {
                        // Core constructors consume the mnemonic, while the original
                        // source tokens passed to CompileSyntax retain the full spelling.
                        currToken = new SyntaxToken(mnemonic, currToken.Line, currToken.StartColumn,
                            currToken.EndColumn, currToken.Scopes.DataSource);
                        currLine[0] = currToken;
                    }
                }
                else
                    resolved = OpcodeFactory.TryResolveMnemonic(spelling, out opcodeId);

                string statementKeyword = resolved && !opcodeId.IsCore
                    ? string.Empty : currToken.Source.ToLowerInvariant();
                var tail = currLine.Skip(1).ToArray();
                if (statementKeyword == "surrender")
                {
                    if (tail.Length != 1 || !System.Text.RegularExpressions.Regex.IsMatch(tail[0].Source, @"\A[A-Za-z_][A-Za-z0-9_]{0,62}\z"))
                        throw new SyntaxException(0xBAD08C, "Expected surrender capabilityName.");
                    opCodes.Add(new POP { Expression = new ScalarExpressionFragment("capability-surrender",
                        tail[0].Source, []) { Tokens = [.. currLine] } });
                    continue;
                }
                if (statementKeyword == "capability")
                {
                    if (tail.Length != 3 ||
                        !System.Text.RegularExpressions.Regex.IsMatch(tail[0].Source, @"\A[A-Za-z_][A-Za-z0-9_]{0,62}\z") ||
                        tail[1].Source is not ("loan" or "expose") ||
                        !System.Text.RegularExpressions.Regex.IsMatch(tail[2].Source, @"\At_[A-Za-z0-9_]+\z"))
                        throw new SyntaxException(0xBAD08C, "Expected capability name loan|expose t_Content.");
                    // Source declaration marker, not a stack POP. Only the
                    // owned nominal lowering admits this AST category.
                    opCodes.Add(new POP { Expression = new ScalarExpressionFragment("capability-declaration",
                        tail[0].Source, [
                            new ScalarExpressionFragment("capability-kind", tail[1].Source, []) { Tokens = [tail[1]] },
                            new ScalarExpressionFragment("symbol", tail[2].Source, []) { Tokens = [tail[2]] }
                        ]) { Tokens = [.. currLine] } });
                    continue;
                }
                bool richPush = statementKeyword == "push" && (ScalarExpressions.RequiresExpression(tail) ||
                    tail.Length == 1 && (ScalarLiterals.IsBoolean(tail[0].Source) || ScalarLiterals.IsCharacter(tail[0].Source)));
                if (richPush)
                {
                    opCodes.Add(new PUSH([]) { Expression = ScalarExpressions.Parse(tail) });
                    continue;
                }
                if (statementKeyword == "return" && tail.Length != 0 &&
                    !tail[0].Source.StartsWith("t_", StringComparison.OrdinalIgnoreCase))
                {
                    opCodes.Add(new RETURN { Expression = ScalarExpressions.Parse(tail) });
                    continue;
                }
                bool namedMutation = !resolved &&
                    !currToken.Scopes.Helper.IsStorageType && !currToken.Scopes.Helper.IsModifier &&
                    (EntityDesignation.StartsPathStatement(currLine) ||
                     System.Text.RegularExpressions.Regex.IsMatch(
                         string.Join(" ", currLine.Select(token => token.Source)), @"\A[A-Za-z_]\w*\s*\("));
                if (namedMutation || !resolved && statementKeyword.StartsWith('(') || statementKeyword.StartsWith('@') || statementKeyword is "++" or "--" || statementKeyword.StartsWith("++") || statementKeyword.StartsWith("--"))
                {
                    var expression = ScalarExpressions.Parse([.. currLine]);
                    if (!ScalarExpressions.IsMutation(expression) && expression.Operator is not ("method-call" or "delegate-call"))
                        throw new SyntaxException(0xBAD08C, "Only mutations, instance calls and delegated calls may be standalone expressions.");
                    opCodes.Add(new POP { Expression = expression });
                    continue;
                }
                // TextMate separates unary signs from decimal literals.
                int typeIndex = 0;
                TypeModifiers declarationModifiers = TypeModifiers.None;
                while (typeIndex < currLine.Count && currLine[typeIndex].Scopes.Helper.IsModifier)
                    declarationModifiers |= SourceTypeSyntax.ReadModifier(currLine[typeIndex++]);
                bool declarationLine = typeIndex < currLine.Count && currLine[typeIndex].Scopes.Helper.IsStorageType;
                int initializerIndex = typeIndex + 2;
                bool dynamicInitializer = declarationLine && currLine.Count > initializerIndex &&
                    (currLine[initializerIndex].Source == "=" ||
                     ScalarExpressions.RequiresExpression(currLine.Skip(initializerIndex)) ||
                     currLine.Count > initializerIndex + 2 ||
                     currLine.Count == initializerIndex + 2 && currLine[initializerIndex].Source is not ("+" or "-"));
                bool conditionLine = statementKeyword is "if" or "while" &&
                    ScalarExpressions.IsCondition(currLine.Skip(1));
                bool selectorLine = statementKeyword == "switch" && SWITCH.HasSelector(tail);
                for (int i = 1; !conditionLine && !selectorLine && !dynamicInitializer && statementKeyword != "call" && i + 1 < currLine.Count; i++)
                {
                    if (currLine[i].Source is not ("-" or "+") || !(currLine[i + 1].Scopes.Helper.IsNumericInt || currLine[i + 1].Scopes.Helper.IsNumericHex || currLine[i + 1].Scopes.Helper.IsNumericBinary)) continue;
                    var sign = currLine[i];
                    var number = currLine[i + 1];
                    currLine[i] = new SyntaxToken(sign.Source + number.Source, sign.Line,
                        sign.StartColumn, number.EndColumn, [.. number.Scopes.DataSource]);
                    currLine.RemoveAt(i + 1);
                }

                if (declarationLine)
                {
                    if (currLine.Count < initializerIndex || (!dynamicInitializer && currLine.Count > initializerIndex + 1))
                        throw new SyntaxException(0xBAD06A, "Variable declaration expects a type, name, and optional initializer.");
                    var labelToken = currLine[typeIndex + 1];
                    var valueToken = !dynamicInitializer && currLine.Count == initializerIndex + 1 ? currLine[initializerIndex] : null;
                    ScalarExpressionFragment? initializer = dynamicInitializer
                        ? ScalarExpressions.Parse(currLine.Skip(currLine[initializerIndex].Source == "=" ? initializerIndex + 1 : initializerIndex).ToArray()) : null;
                    if (initializer is not null && ScalarExpressions.References(initializer).Contains(labelToken.Source, StringComparer.Ordinal))
                        throw new SyntaxException(0xBAD06A, "A binding cannot reference itself in its initializer.");

                    var ubytecType = SourceTypeSyntax.Resolve(currLine[typeIndex], declarationModifiers, nominalResolver);

                    if ((ubytecType.Modifiers & TypeModifiers.Secret) != 0)
                        throw new SyntaxException(0xBAD06A, "Secret frame storage is not supported.");
                    var variableFragment = new VariableExpressionFragment(ubytecType, labelToken.Source, valueToken?.Source)
                    {
                        Tokens = [.. currLine]
                    };

                    var varOp = new VAR(variableFragment) { Expression = initializer };

                    if (currentBlock is not null)
                        MergeVariables(currentBlock, varOp);

                    opCodes.Add(varOp);
                    continue;
                }

                if (!resolved)
                    throw new Exception($"Unknown instruction: {currToken}");
                else
                {
                    var instructionAndOperands = new Queue<ValueType>();
                    // Core-specific syntax does not apply to extension IDs.
                    byte byteCode = opcodeId.IsCore ? opcodeId.ExtendedOpCode : OpcodeId.ESCAPE;

                    bool namedInstruction = (byteCode == BLOCK.OP && currLine.Skip(1).Any(t =>
                        t.Source.Contains('(') || t.Source.Equals("checked", StringComparison.OrdinalIgnoreCase))) ||
                        conditionLine || selectorLine || byteCode == FunctionOperations.CALL.OP || byteCode == FunctionOperations.FNADDR.OP ||
                        ((byteCode == MemoryOperations.LOAD.OP || byteCode == MemoryOperations.STORE.OP) &&
                            currLine.Count > 1 && !currLine[1].Source.StartsWith("t_", StringComparison.OrdinalIgnoreCase) && !currLine[1].Scopes.DataSource.Any(s => s.StartsWith("constant.")));

                    // Symbolic instructions keep their names in tokens; numeric instructions use operands.
                    for (int i = 1; !namedInstruction && i < currLine.Count; i++)
                    {
                        var currLineToken = currLine[i];
                        if (string.IsNullOrWhiteSpace(currLineToken.Source) || currLineToken.Scopes.Length == 0 || currLineToken.Scopes.Length == 1 && currLineToken.Scopes.Helper.IsSource) continue;

                        //if (currLineToken.Source.StartsWith("@", StringComparison.OrdinalIgnoreCase))
                        //{
                        //    var trimmed = currLineToken.Source.Remove(0, 1);
                        //    foreach (VAR variableOp in opCodes.Where(t => t.OpCode == 0x10).Select(v => (VAR)v))
                        //        if (variableOp.Variable.Name == trimmed)
                        //            ProcessOperand(
                        //                new SyntaxToken(variableOp.Variable.Value?.ToString() ?? string.Empty, currLineToken.Line, currLineToken.StartColumn + 1, currLineToken.EndColumn, [.. currLineToken.Scopes, "entity.name.var.reference.ubytec"]),
                        //                instructionAndOperands);
                        //}
                        //else

                        try
                        {
                            ProcessOperand(currLineToken, instructionAndOperands, nominalResolver, opcodeId.IsCore && byteCode is BLOCK.OP or LOOP.OP);
                        }
                        catch(Exception e)
                        {
                            throw new SyntaxException(0xD7D2BB3DFE8411EA, e.Message);
                        }
                    }

                    IOpCode op = OpcodeFactory.Create(opcodeId, [], [.. currLine], [.. instructionAndOperands]);
                    // Now handle special constructs:
                    switch (op)
                    {
                        case BLOCK:
                        case IF:
                        case LOOP:
                        case WHILE:
                        case SWITCH:
                            {
                                var blockOp = (IBlockOpCode)op;
                                InheritVariables(currentBlock, blockOp);
                                blockStack.Push(blockOp);
                                break;
                            }
                        case ELSE:
                            {
                                if (blockStack.Count > 0 && blockStack.Peek() is IF ifOp)
                                {
                                    blockStack.Pop();
                                    currentBlock = blockStack.Count > 0 ? blockStack.Peek() : null;
                                }

                                var elseOp = (ELSE)op;
                                InheritVariables(currentBlock, elseOp);
                                blockStack.Push(elseOp);
                                break;
                            }
                        case END:
                            {
                                if (blockStack.Count > 0)
                                    blockStack.Pop();
                                break;
                            }

                        // Opcodes con efecto de control de flujo o salidas:
                        case BREAK:
                        case CONTINUE:
                        case RETURN:
                            {
                                // Estos podrían validar si hay contexto válido o tipo de retorno esperado.
                                // Por ahora no hacemos nada extra con ellos.
                                break;
                            }

                        // Operaciones neutras o constantes:
                        case TRAP:
                        case NOP:
                        case CLEAR:
                        case DEFAULT:
                        case NULL:
                            {
                                // Estas instrucciones se ejecutan tal cual sin manipular el stack de bloques.
                                break;
                            }

                        // Casos especiales con saltos condicionados
                        case BRANCH:
                            {
                                var branchOp = (BRANCH)op;
                                InheritVariables(currentBlock, branchOp);
                                blockStack.Push(branchOp);
                                break;
                            }

                        default:
                            {
                                // Data operations do not change the structured block stack.
                                break;
                            }
                    }

                    opCodes.Add(op);
                }
            }

            return [.. opCodes];
        }

        // Physical newlines delimit complete legacy instructions, not incomplete
        // expressions. Use exactly the same logical statements for parsing and
        // AST source attribution; never rewrite the tokens' physical coordinates.
        private static IEnumerable<List<SyntaxToken>> ReadStatements(SyntaxToken[] code, bool requireStatementTerminators = true, Action<SyntaxToken>? missingTerminator = null)
        {
            int index = 0;
            while (index < code.Length)
            {
                var statement = ReadStatement(code, ref index, requireStatementTerminators: requireStatementTerminators, missingTerminator: missingTerminator);
                if (statement.Count != 0) yield return statement;
            }
        }

        internal static List<SyntaxToken> ReadStatement(SyntaxToken[] code, ref int index, bool inlineReturn = false, bool requireStatementTerminators = true, Action<SyntaxToken>? missingTerminator = null)
        {
            var statement = new List<SyntaxToken>();
            int depth = 0;
            int line = -1;
            bool terminated = false;
            while (index < code.Length)
            {
                var token = code[index];
                if (inlineReturn && token.Source == "}") break;
                if (string.IsNullOrWhiteSpace(token.Source) ||
                    token.Scopes.DataSource.Any(scope => scope.StartsWith("comment.")))
                {
                    index++;
                    continue;
                }

                if (!requireStatementTerminators && statement.Count != 0 && token.Line != line &&
                    depth == 0 && !NeedsContinuation(statement[^1]))
                    break;

                index++;
                bool quoted = token.Scopes.DataSource.Any(scope => scope.StartsWith("string.") ||
                    scope.StartsWith("constant.character")) || ScalarLiterals.IsCharacter(token.Source);
                if (!quoted && token.Source == ";") { terminated = true; break; }
                if (!quoted)
                {
                    // TextMate may attach a terminator to a reference token.
                    int separator = token.Source.IndexOf(';');
                    if (separator >= 0)
                    {
                        if (!string.IsNullOrWhiteSpace(token.Source[(separator + 1)..]))
                            throw new FormatException("Unexpected text after statement terminator.");
                        if (separator != 0)
                            statement.Add(new SyntaxToken(token.Source[..separator], token.Line,
                                token.StartColumn, token.StartColumn + separator, [.. token.Scopes.DataSource]));
                        terminated = true;
                        break;
                    }
                }
                statement.Add(token);
                line = token.Line;
                if (!quoted)
                    foreach (char ch in token.Source)
                    {
                        if (ch is '(' or '[') depth++;
                        else if (ch is ')' or ']') depth = Math.Max(0, depth - 1);
                    }
            }
            if (requireStatementTerminators && statement.Count != 0 && !terminated)
                throw new FormatException($"Expected ';' after statement starting at line {statement[0].Line + 1}.");
            if (statement.Count != 0 && !terminated) missingTerminator?.Invoke(statement[^1]);
            return statement;
        }

        private static bool NeedsContinuation(SyntaxToken token)
        {
            if (token.Scopes.Helper.IsStorageType ||
                token.Scopes.DataSource.Any(scope => scope.StartsWith("string.") ||
                    scope.StartsWith("constant.character")) || ScalarLiterals.IsCharacter(token.Source))
                return false;
            // Do not treat postfix ++/-- or a compact authority suffix ending
            // in '>' as an unfinished expression.
            string source = token.Source.TrimEnd();
            if (source.EndsWith("++", StringComparison.Ordinal) ||
                source.EndsWith("--", StringComparison.Ordinal)) return false;
            return source is "=" or "+" or "-" or "*" or "/" or "%" or "&" or "|" or "^" or
                "&&" or "||" or "==" or "!=" or "<=" or ">=" or "<" or "<<" or ">>" or "<<<" or ">>>" or
                "," or "." or "!" or "@" or "using";
        }

        /// <summary>
        /// Processes a single operand token, classifying it (numeric literal, type token, operator, etc.)
        /// and enqueues the corresponding value(s) into the instruction operand queue.
        /// </summary>
        /// <param name="token">
        /// The <see cref="SyntaxToken"/> representing the operand to process
        /// (with source text and scope metadata).
        /// </param>
        /// <param name="instructionAndOperands">
        /// A <see cref="Queue{ValueType}"/> into which parsed operand values are enqueued
        /// for subsequent opcode creation.
        /// </param>
        /// <param name="nominalResolver">Optional resolver for nominal type identifiers.</param>
        /// <param name="supportsNominalType">Whether the instruction accepts nominal type operands.</param>
        /// <exception cref="IlegalTokenException">
        /// Thrown if the token is recognized as an illegal or invalid operand (e.g., unsupported symbol).
        /// </exception>
        /// <exception cref="SyntaxException">
        /// Thrown if an error occurs during parsing of a valid token scope (e.g., invalid numeric format).
        /// </exception>
        private static void ProcessOperand(SyntaxToken token, Queue<ValueType> instructionAndOperands,
            Func<string, Guid>? nominalResolver, bool supportsNominalType)
        {
            if (token.Scopes.Helper.IsInvalid) throw new IlegalTokenException(0x484834053EA2B37C, $"Invalid token used as operand: {token.Source}");
            if (token.Scopes.Helper.IsComma || token.Scopes.Helper.IsArrow || token.Scopes.Helper.IsSemicolon || token.Scopes.Helper.IsParentChildSeparator || token.Scopes.Helper.IsScopeSeparator || token.Scopes.Helper.IsKeyValueSeparator) return;
            if (token.Scopes.Helper.IsModifier) return;
            if (token.Scopes.Helper.IsClassLabel || token.Scopes.Helper.IsRecordLabel || token.Scopes.Helper.IsStructLabel || token.Scopes.Helper.IsEnumLabel || token.Scopes.Helper.IsInterfaceLabel || token.Scopes.Helper.IsActionLabel || token.Scopes.Helper.IsFuncLabel || token.Scopes.Helper.IsImplicitVarLabel || token.Scopes.Helper.IsFieldLabel || token.Scopes.Helper.IsExplicitVarLabel) return;
            if (token.Scopes.Helper.IsCommentLineDoubleSlash || token.Scopes.Helper.IsCommentBlock) return;

            else if (token.Scopes.Helper.IsDoubleQuotedString)
            {
                // Doble comilla → cadena normal.
                string rawValue = token.Source;

                // Quita comillas si las incluye el token
                if (rawValue.StartsWith('\"') && rawValue.EndsWith('\"'))
                    rawValue = rawValue[1..^1];

                byte[] stringBytes = Encoding.UTF8.GetBytes(rawValue);

                // Encola longitud como un byte (útil para lectura posterior)
                instructionAndOperands.Enqueue((byte)stringBytes.Length);

                // Encola cada byte del contenido de la cadena
                foreach (var b in stringBytes)
                    instructionAndOperands.Enqueue(b);

                Console.WriteLine($"Double-quoted string processed: \"{rawValue}\" → {stringBytes.Length} bytes");
            }
            else if (token.Scopes.Helper.IsSingleQuotedString)
            {
                char value = ScalarLiterals.CharacterValue(token.Source);
                if (value <= byte.MaxValue) instructionAndOperands.Enqueue((byte)value);
                else instructionAndOperands.Enqueue((ushort)value);
            }
            else if (token.Scopes.Helper.IsBooleanConstant)
                instructionAndOperands.Enqueue((byte)ScalarLiterals.Cell(token.Source));
            else if (token.Scopes.Helper.IsNumericBinary || token.Scopes.Helper.IsNumericHex ||
                     token.Scopes.Helper.IsNumericInt)
                instructionAndOperands.Enqueue(ScalarLiterals.Operand(token.Source));
            else if (token.Scopes.Helper.IsNumericFloat)
                instructionAndOperands.Enqueue(Convert.ToSingle(token.Source, System.Globalization.CultureInfo.InvariantCulture));
            else if (token.Scopes.Helper.IsNumericDouble)
                instructionAndOperands.Enqueue(Convert.ToDouble(token.Source, System.Globalization.CultureInfo.InvariantCulture));
            else if (token.Scopes.Helper.IsStorageType || token.Source.StartsWith("t_", StringComparison.OrdinalIgnoreCase))
            {
                var (primitive, name, flags) = SourceTypeSyntax.Read(token);
                if (primitive == PrimitiveType.CustomType)
                {
                    if (!supportsNominalType)
                        throw new SyntaxException(0xBAD06A, "Opcode has no nominal operand contract.");
                    instructionAndOperands.Enqueue(SourceTypeSyntax.Resolve(token, nominalResolver: nominalResolver));
                }
                else
                {
                    instructionAndOperands.Enqueue(primitive);
                    instructionAndOperands.Enqueue(flags);
                }
            }
            else if (token.Scopes.Helper.IsEqualityOperator || token.Scopes.Helper.IsInequalityOperator ||
                     token.Scopes.Helper.IsLessThanEqualsOperator || token.Scopes.Helper.IsGreaterThanEqualsOperator ||
                     token.Scopes.Helper.IsLessThanOperator || token.Scopes.Helper.IsGreaterThanOperator ||
                     token.Scopes.Helper.IsAdditionOperator || token.Scopes.Helper.IsSubtractionOperator ||
                     token.Scopes.Helper.IsDivisionOperator || token.Scopes.Helper.IsMultiplicationOperator ||
                     token.Scopes.Helper.IsExponentiationOperator || token.Scopes.Helper.IsModuloOperator ||
                     token.Scopes.Helper.IsBitwiseAndOperator || token.Scopes.Helper.IsHashOperator ||
                     token.Scopes.Helper.IsIncrementOperator || token.Scopes.Helper.IsDecrementOperator ||
                     token.Scopes.Helper.IsLogicalAndOperator || token.Scopes.Helper.IsLogicalOrOperator ||
                     token.Scopes.Helper.IsOptionalChaining || token.Scopes.Helper.IsPipeOperator ||
                     token.Scopes.Helper.IsPipeInOperator || token.Scopes.Helper.IsPipeOutOperator ||
                     token.Scopes.Helper.IsNullableCoalescence || token.Scopes.Helper.IsSpreadOperator ||
                     token.Scopes.Helper.IsSchematizeOperator || token.Scopes.Helper.IsAssignOperator)
            {
                // Here we process all other operators.
                // If the operator token is a single character, we enqueue it and pad with 0.
                // If it’s two characters long, we enqueue both characters.
                // For longer operators (if any emerge in the future), we iterate through each character.
                if (token.Source.Length == 1)
                {
                    instructionAndOperands.Enqueue(token.Source[0]);
                    instructionAndOperands.Enqueue(0); // Padding for expected two-byte format
                }
                else if (token.Source.Length == 2)
                {
                    instructionAndOperands.Enqueue(token.Source[0]);
                    instructionAndOperands.Enqueue(token.Source[1]);
                }
                else
                {
                    foreach (char c in token.Source)
                        instructionAndOperands.Enqueue(c);
                }
            }
            else
            {
                throw new IlegalTokenException(0xFDDEFC54BA8E0600, $"Invalid operand: {token}");
            }

        }

        /// <summary>
        /// Inherits variables from a parent opCode (e.g., a block or IF) 
        /// into the child opCode so that they share the same variable context.
        /// </summary>
        /// <param name="parent">The parent opCode holding the variable list.</param>
        /// <param name="child">The child opCode to which the variables will be added.</param>
        private static void InheritVariables(IOpVariableScope? parent, IOpVariableScope child)
        {
            if (parent is null || parent!.Variables is null) return;

            // Each block-like opcode has a `List<Variable> Variables` property
            child.Variables?.Syntaxes.AddRange(parent.Variables?.Syntaxes ?? []);
        }
        /// <summary>
        /// Merges the declared variable (from a VAR instruction) into the 
        /// variable list of the current block-like opCode (BLOCK, IF, LOOP, etc.).
        /// Ensures each block maintains a record of variables declared in its scope.
        /// </summary>
        /// <param name="block">The block opCode (e.g., BLOCK, IF, LOOP).</param>
        /// <param name="varOp">The VAR instruction that contains the newly declared variable.</param>
        private static void MergeVariables(IBlockOpCode block, VAR varOp)
        {
            if (block!.Variables is null) return;

            if (block.Variables == null) return;

            block.Variables?.Syntaxes.Add(varOp.Variable);
        }

        /// <summary>Builds an ordered tree without moving statements ahead of nested blocks.</summary>
        public static (SyntaxTree tree, List<CompileSyntaxError> errors) CompileSyntax(IOpCode[] opCodes, SyntaxToken[] tokens)
            => CompileSyntax(opCodes, tokens, true);

        internal static (SyntaxTree tree, List<CompileSyntaxError> errors) CompileSyntax(IOpCode[] opCodes, SyntaxToken[] tokens, bool requireStatementTerminators, bool singleStatement = false)
        {
            var root = new SyntaxSentence();
            var container = new SyntaxNode((IOpCode?)null) { Children = [] };
            root.Nodes.Push(container);
            var tree = new SyntaxTree(root);
            var active = new Stack<SyntaxNode>();
            active.Push(container);
            var elseSeen = new HashSet<SyntaxNode>();
            var errors = new List<CompileSyntaxError>();
            var rows = singleStatement ? new[] { tokens.ToList() } : ReadStatements(tokens, requireStatementTerminators).ToArray();

            for (int i = 0; i < opCodes.Length; i++)
            {
                var op = opCodes[i];
                int row = i < rows.Length ? rows[i][0].Line : i + 1;
                var node = new SyntaxNode(op) { Children = [], Tokens = i < rows.Length ? rows[i] : [] };
                if (op is END)
                {
                    if (active.Count == 1)
                    {
                        errors.Add(new(row, op, "END has no matching block."));
                        continue;
                    }
                    active.Peek().Children!.Add(node);
                    active.Pop();
                    continue;
                }
                if (op is ELSE)
                {
                    if (active.Peek().Entity is not IF || !elseSeen.Add(active.Peek()))
                    {
                        errors.Add(new(row, op, "ELSE requires an open IF without another ELSE."));
                        continue;
                    }
                }
                active.Peek().Children!.Add(node);
                if (op is IBlockOpCode && op is not ELSE)
                    active.Push(node);
            }
            while (active.Count > 1)
            {
                var unclosed = active.Pop();
                errors.Add(new(unclosed.Tokens?.FirstOrDefault()?.Line ?? 0,
                    (IOpCode)unclosed.Entity!, "Block has no matching END."));
            }
            return (tree, errors);
        }

        /// <summary>Compiles every statement in the tree using a fresh scope context.</summary>
        public static string CompileAST(SyntaxTree tree) => CompileAST(tree, new CompilationScopes());

        /// <summary>Compiles an ordered tree in the caller's function and module context.</summary>
        public static string CompileAST(SyntaxTree tree, CompilationScopes scopes)
        {
            var output = new StringBuilder();
            void Node(SyntaxNode node)
            {
                if (node.Entity is not null)
                {
                    output.AppendLine(node.Entity.Compile(scopes));
                    if (node.Entity is IOpCode op && Ubytec.Language.Tools.Optimization.FunctionValueIR.InvalidatesFrameCopies(op) &&
                        scopes.All.FirstOrDefault(s => s.DeclaredByKeyword is "func" or "action") is { ReloadRegistersAfterEffects: true } frame)
                    {
                        // MOV does not change flags, return values, RSP or residual cells.
                        // Executed only after the complete original operation returns/succeeds.
                        output.AppendLine("; effect-registers: reload after " + op.GetType().Name);
                        foreach (var binding in frame.Symbols.Values.Where(b => b.Register is not null))
                            output.AppendLine($"mov {binding.Register}, qword {binding.Address}");
                    }
                }
                Nodes(node.Children ?? []);
            }
            void Nodes(IEnumerable<SyntaxNode> sequence)
            {
                var nodes = sequence.ToArray();
                for (int i = 0; i < nodes.Length; i++)
                {
                    if (nodes[i].Entity is FunctionOperations.CALL call && (nodes[i].Children?.Count ?? 0) == 0 &&
                        i + 1 < nodes.Length && nodes[i+1].Entity is RETURN { Expression: null } ret && (nodes[i+1].Children?.Count ?? 0) == 0 &&
                        call.CompileTail(scopes) is string tail)
                    {
                        // Validate explicit RETURN types and mark enclosing scopes exactly as for a normal return.
                        _ = ret.Compile(scopes);
                        output.AppendLine(tail);
                        i++;
                    }
                    else Node(nodes[i]);
                }
            }
            void Sentence(SyntaxSentence sentence)
            {
                Nodes(sentence.Nodes.Reverse());
                foreach (var child in sentence.Sentences) Sentence(child);
            }
            Sentence(tree.RootSentence);
            return output.ToString();
        }
    }
}
