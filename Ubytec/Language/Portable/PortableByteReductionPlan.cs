using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Tools.Optimization;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Exact closed normalized UBCM byte-reduction pattern. Admission
/// does not prove arbitrary pointer separation: the generated fast path
/// checks the entire remaining range against its physical activation.
/// The original verified lowering remains the fallback.</summary>
internal sealed record PortableByteReductionPlan(StackBinding Data, StackBinding Length,
    StackBinding Index, StackBinding Sum)
{
    internal static PortableByteReductionPlan? TryCreate(PortableExecutableFunction function, ScopeContext frame)
    {
        if (function.ArgumentTypeIndices.Count != 2 || function.LocalTypeIndices.Count != 2 ||
            frame.ExpectedReturnType is not { Type: PrimitiveType.UInt64, Modifiers: TypeModifiers.None })
            return null;
        var code = function.Instructions;
        int pc = 0;
        bool Op(byte opcode)
        {
            if (pc >= code.Count || code[pc] is not PortableOperandFreeInstruction op || op.OpCode != opcode)
                return false;
            pc++; return true;
        }
        bool Bind(byte opcode, out uint id)
        {
            id = 0;
            if (pc >= code.Count || code[pc] is not PortableMemoryInstruction
                { Mode: PortableMemoryAccessMode.Binding, BindingIndex: uint binding } mem ||
                mem.MemoryOpCode != opcode) return false;
            id = binding; pc++; return true;
        }
        bool Same(byte opcode, uint id) => Bind(opcode, out uint actual) && actual == id;
        bool Zero()
        {
            if (pc >= code.Count || code[pc] is not PortablePushInstruction push ||
                StackCode.DecodeImmediate(push.Immediate) != 0) return false;
            pc++; return true;
        }
        if (code.Count < 20 || code[pc++] is not PortableVariableInstruction first ||
            code[pc++] is not PortableVariableInstruction second || first.BindingIndex == second.BindingIndex ||
            first.BindingIndex is < 2 or > 3 || second.BindingIndex is < 2 or > 3 ||
            !Op(LOOP.OP) || !Bind(MemoryOperations.LOAD.OP, out uint index) ||
            !Bind(MemoryOperations.LOAD.OP, out uint length) || !Op(0x46) ||
            !Zero() || !Op(0x40) || !Op(IF.OP) ||
            pc >= code.Count || code[pc++] is not PortableControlTransferInstruction
                { Operation: BREAK.OP, TargetOrdinal: 0 } || !Op(END.OP) ||
            !Bind(MemoryOperations.LOAD.OP, out uint sum) ||
            !Bind(MemoryOperations.LOAD.OP, out uint data) ||
            !Same(MemoryOperations.LOAD.OP, index) || !Op(0x20) ||
            pc >= code.Count || code[pc++] is not PortableMemoryInstruction
                { MemoryOpCode: 0x50, Mode: PortableMemoryAccessMode.RawTyped, RawType: PrimitiveType.Byte } ||
            !Op(0x20) || !Same(MemoryOperations.STORE.OP, sum) ||
            !Same(MemoryOperations.LOAD.OP, index) || !Op(0x25) ||
            !Same(MemoryOperations.STORE.OP, index))
            return null;

        // Source ++i yields the stored value and discards it. Explicit
        // LOAD/INC/STORE has no such pair. Both leave the same live stack.
        if (pc < code.Count && code[pc] is PortableMemoryInstruction)
            if (!Same(MemoryOperations.LOAD.OP, index) || !Op(StackOperations.POP.OP)) return null;
        if (!Op(END.OP) || !Same(MemoryOperations.LOAD.OP, sum) ||
            pc >= code.Count || code[pc++] is not PortableReturnInstruction || pc != code.Count)
            return null;
        if (data > 1 || length > 1 || data == length || index is < 2 or > 3 ||
            sum is < 2 or > 3 || index == sum)
            return null;
        var bindings = new[] { data, length, index, sum }.Select(id => frame.Symbols[$"b{id}"]).ToArray();
        if (bindings.Any(binding => binding.Type.Type != PrimitiveType.UInt64 ||
            binding.Type.Modifiers != TypeModifiers.None || binding.Region is not null ||
            binding.Register is not null) || bindings[2].ReadOnly || bindings[3].ReadOnly)
            return null;
        return new(bindings[0], bindings[1], bindings[2], bindings[3]);
    }

    /// <summary>Opt-in stable ordinary RAM, page-bounded SSE2. Before each
    /// page's first read, restore canonical UBCM's fault-visible scalar ledger.
    /// No vector read spans a page or the admitted input; alias/wrap/empty
    /// cases fall through to the untouched verified implementation.</summary>
    // Same-runner measurements at 256 KiB showed a regression from
    // feature probing, while 1 MiB and 32 MiB improved. This is a
    // conservative policy, not a universal microarchitectural optimum.
    internal const int AdaptiveAvx2MinBytes = 1 << 20;

    internal string Emit(ScopeContext frame, bool adaptiveAvx2 = false)
    {
        string prefix = frame.StartLabel + "_portable_byte_reduce";
        string kernel = BlockByteReductionPlan.EmitSse2(prefix);
        // Probe only after the alias/range guard and only for a sufficiently
        // large remaining extent. Preserve RBX and the live data base RDX
        // without changing the stack ledger. XGETBV is issued only after
        // OSXSAVE+AVX have been established. R11 holds the kernel choice.
        string dispatch = adaptiveAvx2 ? $$"""
            ; portable-byte-dispatch: runtime AVX2 with SSE2 fallback
            xor r11d, r11d
            mov rax, r10
            sub rax, r8
            cmp rax, {{AdaptiveAvx2MinBytes}}
            jb {{prefix}}_dispatch_done
            mov rsi, rdx
            mov r11, rbx
            xor eax, eax
            cpuid
            cmp eax, 7
            jb {{prefix}}_noavx
            mov eax, 1
            cpuid
            and ecx, 0x18000000
            cmp ecx, 0x18000000
            jne {{prefix}}_noavx
            xor ecx, ecx
            xgetbv
            and eax, 6
            cmp eax, 6
            jne {{prefix}}_noavx
            mov eax, 7
            xor ecx, ecx
            cpuid
            test ebx, 32
            jz {{prefix}}_noavx
            mov rbx, r11
            mov rdx, rsi
            mov r11d, 1
            jmp {{prefix}}_dispatch_done
            {{prefix}}_noavx:
            mov rbx, r11
            mov rdx, rsi
            xor r11d, r11d
            {{prefix}}_dispatch_done:
            """ : "";
        if (adaptiveAvx2)
        {
            string avx = BlockByteReductionPlan.EmitAvx2(prefix + "_avx");
            kernel = $$"""
                test r11d, r11d
                jz {{prefix}}_sse2
                {{avx}}
                jmp {{prefix}}_kernel_done
                {{prefix}}_sse2:
                {{kernel}}
                {{prefix}}_kernel_done:
                """;
        }
        return $$"""
            ; portable-byte-reduction: guarded page-bounded {{(adaptiveAvx2 ? "adaptive SSE2/AVX2" : "SSE2")}}
            mov rdx, qword {{Data.Address}}
            mov r10, qword {{Length.Address}}
            mov r8, qword {{Index.Address}}
            mov r9, qword {{Sum.Address}}
            cmp r8, r10
            jae {{prefix}}_fallback
            mov rdi, rdx
            add rdi, r8
            jc {{prefix}}_fallback
            mov rax, rdx
            add rax, r10
            jc {{prefix}}_fallback
            mov rcx, rax
            dec rcx
            shr rcx, 47
            jnz {{prefix}}_fallback
            ; Protect locals, arguments, saved frame, return and all 3 evaluation cells.
            lea rcx, [rbp + 32]
            cmp rdi, rcx
            jae {{prefix}}_select
            lea rcx, [rsp - 24]
            cmp rax, rcx
            ja {{prefix}}_fallback
            {{prefix}}_select:
            {{dispatch}}
            {{prefix}}_page:
            cmp r8, r10
            jae {{prefix}}_done
            lea rdi, [rdx + r8]
            test rdi, 15
            jnz {{prefix}}_byte
            mov rcx, r10
            sub rcx, r8
            mov rsi, rdi
            and esi, 4095
            neg rsi
            add rsi, 4096
            cmp rsi, rcx
            cmova rsi, rcx
            and rsi, -16
            jz {{prefix}}_byte
            mov qword [rsp - 8], r9
            mov qword [rsp - 24], r8
            mov qword [rsp - 16], rdi
            lea rsp, [rsp - 8]
            mov rax, rdi
            movzx eax, byte [rax]
            mov rcx, rsi
            {{kernel}}
            add r9, rax
            add r8, rcx
            mov qword {{Sum.Address}}, r9
            mov qword {{Index.Address}}, r8
            mov qword [rsp], r8
            movzx eax, byte [rdi - 1]
            mov qword [rsp - 8], rax
            lea rax, [r8 - 1]
            mov qword [rsp - 16], rax
            lea rsp, [rsp + 8]
            jmp {{prefix}}_page
            {{prefix}}_byte:
            mov qword [rsp - 8], r9
            mov qword [rsp - 24], r8
            mov qword [rsp - 16], rdi
            lea rsp, [rsp - 8]
            mov rax, rdi
            movzx eax, byte [rax]
            mov qword [rsp - 8], rax
            add r9, rax
            mov qword {{Sum.Address}}, r9
            inc r8
            mov qword {{Index.Address}}, r8
            lea rsp, [rsp + 8]
            mov qword [rsp - 8], r8
            jmp {{prefix}}_page
            {{prefix}}_done:
            ; Normalized WHILE evaluates compare/zero/EQ before BREAK:
            ; its final PUSH zero overwrites S-16, unlike legacy WHILE.
            mov qword [rsp - 16], 0
            mov rax, r9
            mov qword [rsp - 8], rax
            jmp {{frame.EndLabel}}
            {{prefix}}_fallback:
            """;
    }
}
