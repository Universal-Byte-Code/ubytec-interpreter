using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Open a repeating block with no implicit exit condition.</summary>
        /// <param name="BlockType">Optional block type.</param>
        /// <param name="Variables">Variables declared in the loop.</param>
        public readonly record struct LOOP(UType? BlockType = null, SyntaxExpression? Variables = null) : IBlockOpCode, IOpVariableScope, IOpCodeFactory, IEquatable<LOOP>
        {
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x03;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;

            /// <summary>Construct the instruction from source operands, rejecting unsupported forms.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                if (operands.Length == 0) return new LOOP { Variables = new([.. variables]) };
                if (operands.Length == 1 && operands[0] is PrimitiveType typeByte)
                    return new LOOP { BlockType = new(type: typeByte), Variables = new([.. variables]) };
                if (operands.Length == 2 && operands[0] is PrimitiveType primitive && operands[1] is TypeModifiers flags)
                {
                    var typeWithFlags = new UType(primitive, flags, Types.FromPrimitive(primitive), primitive.ToString());
                    return new LOOP { BlockType = typeWithFlags, Variables = new([.. variables]) };
                }
                if (operands.Length == 1 && operands[0] is UType nominal &&
                    nominal.Type == PrimitiveType.CustomType && nominal.ID.HasValue && nominal.ID.Value != Guid.Empty)
                    return new LOOP { BlockType = nominal, Variables = new([.. variables]) };
                throw new SyntaxException(0x03BADBEEF, $"LOOP opcode received unexpected number of operands: {operands.Length}");
            }

            /// <summary>Emit this instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);

            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                string loopStartLabel = NextLabel(scopes, "loop");
                string loopEndLabel = NextLabel(scopes, "end_loop");
                scopes.Push(new() { StartLabel = loopStartLabel, EndLabel = loopEndLabel, ExpectedReturnType = BlockType, DeclaredByKeyword = "loop" });
                return $"{loopStartLabel}: ; LOOP start";
            }
        }
    }
}
