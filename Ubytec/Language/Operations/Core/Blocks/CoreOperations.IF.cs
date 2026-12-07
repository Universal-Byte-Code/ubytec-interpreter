using System.Text;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations
{
    public static partial class CoreOperations
    {
        /// <summary>Open a conditional block; the native path consumes a stack condition when no explicit expression is present.</summary>
        public readonly record struct IF() : IBlockOpCode, IOpVariableScope, IOpCodeFactory, IEquatable<IF>
        {
            /// <summary>Optional conditional block type.</summary>
            public readonly UType? BlockType { get; init; } = null;
            /// <summary>Optional source condition expression.</summary>
            public readonly SyntaxExpression? Condition { get; init; } = null;
            /// <summary>Variables declared in the conditional scope.</summary>
            public readonly SyntaxExpression? Variables { get; init; } = null;
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x04;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;

            /// <summary>Construct the instruction from source operands, rejecting unsupported forms.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                if (TryTokenCondition(tokens, out var tokenCondition, out var tokenType))
                    return new IF { Condition = tokenCondition, BlockType = tokenType, Variables = new([.. variables]) };
                if (operands.Length == 0) return new IF { Variables = new([.. variables]) };
                if (operands.Length == 4)
                {
                    var left = operands[0]; var opLower = Convert.ToByte(operands[1]); var opUpper = Convert.ToByte(operands[2]); var right = operands[3];
                    string equals = opUpper == 0 ? new string([(char)opLower]) : new string([(char)opLower, (char)opUpper]);
                    return new IF { BlockType = new(type: PrimitiveType.Default), Condition = new(new ConditionExpressionFragment(left, equals, right) { Tokens = [.. tokens.Skip(1)] }), Variables = new([.. variables]) };
                }
                if (operands.Length == 5 && operands[0] is PrimitiveType blockType)
                {
                    var left = operands[1]; var opLower = Convert.ToByte(operands[2]); var opUpper = Convert.ToByte(operands[3]); var right = operands[4];
                    string equals = opUpper == 0 ? new string([(char)opLower]) : new string([(char)opLower, (char)opUpper]);
                    return new IF { BlockType = new(type: blockType), Condition = new(new ConditionExpressionFragment(left, equals, right) { Tokens = [.. tokens.Skip(1)] }), Variables = new([.. variables]) };
                }
                if (operands.Length == 2 && operands[0] is byte typeByte && operands[1] is byte flagsByte)
                    return new IF { BlockType = UType.FromOperands(typeByte, flagsByte), Variables = new([.. variables]) };
                if (operands.Length >= 2 && operands[^1] is byte finalFlags && operands[..^1].All(o => o is byte))
                    return new IF { BlockType = new UType(PrimitiveType.CustomType, (TypeModifiers)finalFlags), Variables = new([.. variables]) };
                throw new SyntaxException(0x04BADBEEF, $"IF opcode received unexpected number of operands: {operands.Length}");
            }

            /// <summary>Emit this instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);

            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                if (!ValidateConditionalBlockType(BlockType?.Type == PrimitiveType.Default ? PrimitiveType.Bool : BlockType?.Type ?? PrimitiveType.Bool))
                    throw new SyntaxStackException(0x04BAD1CE, $"Invalid IF blockType {BlockType}");
                string ifEndLabel = NextLabel(scopes, "end_if");
                string ifLabel = NextLabel(scopes, "if");
                scopes.Push(new() { StartLabel = ifLabel, EndLabel = ifEndLabel, ExpectedReturnType = BlockType?.Type != PrimitiveType.Default ? BlockType : scopes.PeekOrDefault()?.ExpectedReturnType, DeclaredByKeyword = "if" });
                var output = new StringBuilder().AppendLine($"{ifLabel}: ; IF start");
                if (Condition is null) output.AppendLine($"pop rax\n  test rax, rax\n  je {ifEndLabel}");
                else output.Append(EmitConditionFragments(Condition.Syntaxes, ifEndLabel, scopes, BlockType));
                return output.ToString();
            }
        }
    }
}
