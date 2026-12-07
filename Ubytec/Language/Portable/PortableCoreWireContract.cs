namespace Ubytec.Language.Portable;

/// <summary>
/// Fixed v0 operand-free wire identities. Source AST fields, compiler lowering,
/// and reflection cannot change which bytes a verifier admits.
/// Structured instructions with separately validated operands are excluded.
/// </summary>
internal static class PortableCoreWireContract
{
    internal static bool IsOperandFree(byte opcode) => opcode is
        0x00 or 0x01 or 0x03 or 0x04 or 0x05 or 0x06 or 0x0B or 0x0C or 0x0D or 0x0E or 0x0F or
        >= 0x12 and <= 0x17 or >= 0x19 and <= 0x1C or
        >= 0x20 and <= 0x2A or >= 0x30 and <= 0x36 or >= 0x40 and <= 0x49;
}
