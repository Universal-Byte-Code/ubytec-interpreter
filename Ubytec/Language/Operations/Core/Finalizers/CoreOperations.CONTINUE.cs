using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Transfer control to the start of an eligible enclosing loop.</summary>
        /// <param name="LabelIDx">Optional source label selecting the loop target.</param>
        public readonly record struct CONTINUE(int? LabelIDx) : IOpCode, IOpCodeFactory, IEquatable<CONTINUE>
        {
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x08;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;

            /// <summary>Construct the instruction from source operands, rejecting unsupported forms.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                if (operands.Length == 0)
                    return new CONTINUE(null);

                if (operands.Length == 1)
                    return new CONTINUE(StackCode.Index(nameof(CONTINUE), operands, int.MaxValue));

                throw new SyntaxException(0x08BADBEEF, $"CONTINUE opcode received unexpected operands: {string.Join(", ", operands.Select(o => o?.ToString() ?? "null"))}");
            }

            /// <summary>Emit this instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) =>
                ((IOpCode)this).Compile(scopes);

            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                var target = TransferTarget(scopes, LabelIDx, true);
                return $"jmp {target.StartLabel} ; CONTINUE";
            }
        }
    }
}
