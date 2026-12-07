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
        /// <summary>Open the alternate arm of a preceding conditional block.</summary>
        /// <param name="BlockType">Optional block type.</param>
        /// <param name="Variables">Variables declared in the alternate arm.</param>
        public readonly record struct ELSE(UType? BlockType = null, SyntaxExpression? Variables = null) : IBlockOpCode, IOpVariableScope, IOpCodeFactory, IEquatable<ELSE>
        {
            /// <summary>Assigned core opcode byte.</summary>
            public const byte OP = 0x05;
            /// <summary>Core opcode byte of this instruction.</summary>
            public readonly byte OpCode => OP;
            /// <summary>Construct the instruction from source operands, rejecting unsupported forms.</summary>
            public static IOpCode CreateInstruction(VariableExpressionFragment[] variables, SyntaxToken[] tokens, params ValueType[] operands)
            {
                if (operands.Length == 0) return new ELSE { BlockType = new(type: PrimitiveType.Default), Variables = new([.. variables]) };
                if (operands.Length == 1 && operands[0] is PrimitiveType blockType) return new ELSE { BlockType = new(type: blockType), Variables = new([.. variables]) };
                throw new SyntaxException(0x05BADBEEF, $"ELSE opcode received unexpected operands: {string.Join(", ", operands.Select(o => o?.ToString() ?? "null"))}");
            }
            /// <summary>Emit this instruction through the native compilation path.</summary>
            public string Compile(CompilationScopes scopes) => ((IOpCode)this).Compile(scopes);
            string IUbytecEntity.Compile(CompilationScopes scopes)
            {
                if (!ValidateConditionalBlockType(BlockType?.Type == PrimitiveType.Default ? PrimitiveType.Bool : BlockType?.Type ?? PrimitiveType.Bool)) throw new SyntaxStackException(0x05BAD1CE, $"Invalid ELSE blockType {BlockType}");
                if (scopes.Count == 0) throw new SyntaxStackException(0x05FACADE, "ELSE without matching IF");
                var (scope, _) = scopes.Pop();
                if (scope.DeclaredByKeyword != "if") throw new SyntaxStackException(0x051F1F1F, "ELSE without preceding IF block");
                var elseEndLabel = NextLabel(scopes, "end_else");
                var elseStartLabel = NextLabel(scopes, "else");
                scopes.Push(new() { StartLabel = elseStartLabel, EndLabel = elseEndLabel, ExpectedReturnType = BlockType?.Type != PrimitiveType.Default ? BlockType : scope.ExpectedReturnType, DeclaredByKeyword = "else" });
                return $"  jmp {elseEndLabel}     ; Jump over ELSE part\n{scope.EndLabel}:    ; {scope.StartLabel} END\n{elseStartLabel}:  ; Start ELSE block";
            }
        }
    }
}
