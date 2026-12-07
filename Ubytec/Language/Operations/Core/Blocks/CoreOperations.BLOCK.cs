using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Open a lexical block, optionally declaring a result and a scalar input contract.</summary>
        /// <param name="BlockType">Optional result type.</param>
        /// <param name="Variables">Variables declared in the block scope.</param>
        /// <param name="InputTypes">Ordered scalar input types for a contract block, when supplied.</param>
        /// <param name="Checked">Whether the explicit block contract requests checked conversion.</param>
        /// <param name="LabelIDx">Optional source label identifier.</param>
        public readonly record struct BLOCK(UType? BlockType = null, SyntaxExpression? Variables = null,
            UType[]? InputTypes = null, bool Checked = false, int? LabelIDx = null) : IBlockOpCode, IOpVariableScope, IOpCodeFactory, IEquatable<BLOCK>
        {
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x02;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;

            /// <summary>Construct the instruction from source operands, rejecting unsupported forms.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                if (tokens.Skip(1).Any(t => t.Source.Contains('(') ||
                    t.Source.Equals("checked", StringComparison.OrdinalIgnoreCase)))
                    return ParseContract(tokens, variables);

                if (operands.Length == 0)
                    return new BLOCK { Variables = new([.. variables]) };

                if (operands.Length == 1 && operands[0] is PrimitiveType typeByte)
                    return new BLOCK { BlockType = new(type: typeByte), Variables = new([.. variables]) };

                if (operands.Length == 2 && operands[0] is PrimitiveType primitive && operands[1] is TypeModifiers flags)
                {
                    var typeWithFlags = new UType(primitive, flags, Types.FromPrimitive(primitive), primitive.ToString());
                    return new BLOCK { BlockType = typeWithFlags, Variables = new([.. variables]) };
                }

                if (operands.Length == 1 && operands[0] is UType nominal &&
                    nominal.Type == PrimitiveType.CustomType && nominal.ID.HasValue && nominal.ID.Value != Guid.Empty)
                    return new BLOCK { BlockType = nominal, Variables = new([.. variables]) };

                throw new SyntaxException(0x02BADBEEF,
                    $"BLOCK opcode received unrecognized operands: {string.Join(", ", operands.Select(o => o?.ToString() ?? "null"))}");
            }

            private static BLOCK ParseContract(SyntaxToken[] tokens, VariableExpressionFragment[] variables)
            {
                string source = string.Join(" ", tokens.Select(t => t.Source));
                var match = System.Text.RegularExpressions.Regex.Match(source,
                    @"\Ablock\s+(?:(checked)\s+)?(?:(\d+)\s+)?(?:\(\s*([^()]*)\s*\)\s*-\s*>\s*)?(t_\w+)\s*\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                if (!match.Success || (!match.Groups[1].Success && !match.Groups[3].Success))
                    throw new SyntaxException(0xBAD091, "BLOCK expects [checked] [label] (input types) -> result type.");
                UType ParseType(string value, bool result)
                {
                    if (!value.StartsWith("t_", StringComparison.OrdinalIgnoreCase) ||
                        !Enum.TryParse<PrimitiveType>(value[2..], true, out var primitive))
                        throw new SyntaxException(0xBAD092, "Invalid BLOCK contract type.");
                    var type = new UType(primitive);
                    if (!(result && primitive == PrimitiveType.Void) && !FunctionCode.IsCellType(type))
                        throw new SyntaxException(0xBAD092, "BLOCK contract types must be scalar; only the result may be void.");
                    return type;
                }
                string inputText = match.Groups[3].Value.Trim();
                UType[] inputs = inputText.Length == 0 ? [] : inputText.Split(',').Select(x => ParseType(x.Trim(), false)).ToArray();
                if (inputs.Length > 1024) throw new SyntaxException(0xBAD093, "Too many BLOCK inputs.");
                int? label = null;
                if (match.Groups[2].Success)
                {
                    if (!int.TryParse(match.Groups[2].Value, out int value))
                        throw new SyntaxException(0xBAD094, "BLOCK label is out of range.");
                    label = value;
                }
                return new BLOCK(ParseType(match.Groups[4].Value, true), new([.. variables]), inputs, match.Groups[1].Success, label);
            }

            /// <summary>Emit this instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);

            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                string blockLabel = NextLabel(scopes, "block");
                string endLabel = NextLabel(scopes, "end_block");
                scopes.Push(new() { StartLabel = blockLabel, EndLabel = endLabel, ExpectedReturnType = BlockType,
                    DeclaredByKeyword = "block", IsContractBlock = InputTypes is not null,
                    CheckedBlockResult = Checked, LabelIndex = LabelIDx });
                var output = new System.Text.StringBuilder($"{blockLabel}: ; BLOCK start");
                if (InputTypes is not null)
                {
                    for (int i = 0; i < InputTypes.Length; i++)
                    {
                        int offset = checked((InputTypes.Length - 1 - i) * 8);
                        output.AppendLine().AppendLine($"  mov rax, qword [rsp + {offset}]");
                        output.AppendLine(FunctionCode.CanonicalizeBlockCell(InputTypes[i], Checked, scopes));
                        output.Append($"  mov qword [rsp + {offset}], rax");
                    }
                }
                return output.ToString();
            }
        }
    }
}
