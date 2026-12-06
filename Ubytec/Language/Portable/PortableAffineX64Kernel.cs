using System.Text;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

// Closed arithmetic code-generation unit. This is intentionally separate
// from PortableX64Backend's indexed PMF ABI: that profile may observe raw
// residual stack bytes, whereas this kernel consumes only private cells.
// No guest memory, stack, authority, event IDs, or fuel is accessed here.
internal readonly record struct PortableAffineX64Kernel(int Period, int Iterations,
    int Inputs, int PeakCells, PrimitiveType? Type, PortableAffinePair Transform)
{
    internal long SemanticInstructions => (long)Period * Iterations;

    // Internal register ABI: x=r8, y=r9; result=(rax,rdx).
    // Only caller-saved r10 is scratch. Original inputs remain intact
    // until both outputs are computed. No flag preservation is promised.
    // Constants are embedded with full 64-bit precision, never truncated
    // to the sign-extended immediate form of IMUL or ADD.
    internal string EmitBody()
    {
        if (Period is < 3 or > 256 || Iterations < 1 || Inputs is < 1 or > 2 ||
            PeakCells < Inputs)
            throw new InvalidOperationException("Invalid affine native kernel.");
        var asm = new StringBuilder();
        asm.AppendLine("; certified affine value kernel; no temporal authority");
        EmitForm(asm, "rax", Transform.X);
        EmitForm(asm, "rdx", Transform.Y);
        return asm.ToString().ReplaceLineEndings("\n");
    }

    private static void EmitForm(StringBuilder asm, string output, PortableAffinePair.Form form)
    {
        asm.AppendLine($"mov {output}, 0x{form.Constant:X16}");
        EmitTerm(asm, output, "r8", form.X);
        EmitTerm(asm, output, "r9", form.Y);
    }

    private static void EmitTerm(StringBuilder asm, string output, string input, ulong coefficient)
    {
        if (coefficient == 0) return;
        if (coefficient == 1)
        {
            asm.AppendLine($"add {output}, {input}");
            return;
        }
        if (coefficient == ulong.MaxValue)
        {
            asm.AppendLine($"sub {output}, {input}");
            return;
        }
        // IMUL's low 64 bits agree with unsigned ring multiplication.
        asm.AppendLine($"mov r10, 0x{coefficient:X16}");
        asm.AppendLine($"imul r10, {input}");
        asm.AppendLine($"add {output}, r10");
    }
}
