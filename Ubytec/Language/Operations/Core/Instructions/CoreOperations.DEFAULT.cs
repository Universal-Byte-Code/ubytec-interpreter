using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Mark the default switch arm or emit the legacy default scalar outside a switch.</summary>
        public readonly record struct DEFAULT : IOpCode, IOpCodeFactory, IEquatable<DEFAULT>
        {
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x0E;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;

            /// <summary>Construct the operandless instruction, rejecting unexpected operands.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                // DEFAULT no acepta operandos
                if (operands.Length > 0)
                    throw new SyntaxException(0x0EBADBEEF, $"DEFAULT opcode should not receive any operands, but received: {operands.Length}");

                return new DEFAULT();
            }

            /// <summary>Emit the instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);
            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                if (scopes.PeekOrDefault() is { DeclaredByKeyword: "switch" } selection)
                {
                    if (selection.HasDefault) throw new SyntaxStackException(0xBAD085, "Duplicate SWITCH DEFAULT.");
                    selection.HasDefault = true;
                    return "; SWITCH default";
                }
                return "mov rax, 1\n  push rax";
            }
        }
    }
}