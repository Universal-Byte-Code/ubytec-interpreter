using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Signal an explicit execution trap.</summary>
        public readonly record struct TRAP : IOpCode, IOpCodeFactory, IEquatable<TRAP>
        {
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x00;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;
            /// <summary>Construct the operandless instruction, rejecting unexpected operands.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                // TRAP no acepta operandos, ni variables, ni explicaciones.
                if (operands.Length > 0)
                    throw new SyntaxException(0x00BADBEEF, $"TRAP opcode should not receive any operands, but received: {operands.Length}");

                return new TRAP();
            }
            /// <summary>Emit the instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);
            string IUbytecEntity.Compile(CompilationScopes scopes) => "ud2   ; TRAP";
        }
    }
}