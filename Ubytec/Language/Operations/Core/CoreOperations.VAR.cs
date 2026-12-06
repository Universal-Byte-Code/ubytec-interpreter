using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Initialize a declared variable binding.</summary>
        /// <param name="Variable">Variable declaration and initial value.</param>
        public readonly record struct VAR(VariableExpressionFragment Variable) : IOpCode, IOpCodeFactory, IEquatable<VAR>
        {
            /// <summary>Source-only dynamic initializer.</summary>
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public ScalarExpressionFragment? Expression { get; init; }
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => 0x10;

            /// <summary>Construct the instruction from source operands, rejecting unsupported forms.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                if (operands.Length > 0 || variables.Length > 1)
                    throw new SyntaxException(0x10BADBEEF, $"VAR opcode should not receive any operands, but received: {operands.Length}");

                var variable = variables.FirstOrDefault();

                return new VAR(variable);
            }

            /// <summary>Emit this instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);

            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                var binding = scopes.ResolveSymbol(Variable.Name);
                long value = FunctionCode.InitialValue(Variable.Type, Variable.Value);
                string initial = $"mov rax, 0x{unchecked((ulong)value):X16}\n  mov qword {binding.Address}, rax";
                return Expression is { } expression
                    ? initial + "\n" + ScalarExpressions.CompileNative(expression, null, scopes) + FunctionCode.Store(binding)
                    : initial;
            }
        }
    }
}
