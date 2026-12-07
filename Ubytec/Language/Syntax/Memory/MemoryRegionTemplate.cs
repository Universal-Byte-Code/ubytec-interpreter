namespace Ubytec.Language.Syntax.Memory
{
    /// <summary>Native memory region emission template.</summary>
    /// <param name="SectionName">Assembly section name.</param>
    /// <param name="Alignment">Required alignment in bytes.</param>
    /// <param name="Size">Total region size in bytes.</param>
    /// <param name="DefaultValue">Initial scalar value.</param>
    /// <param name="EmitZeroDirective">Whether to emit a zero-fill directive.</param>
    [CLSCompliant(false)]
    public readonly record struct MemoryRegionTemplate(
        string SectionName,     // p.ej. ".data", ".bss", ".rodata"
        nuint Alignment,        // alineamiento obligatorio en bytes
        nuint Size,             // tamaño total en bytes
        long DefaultValue,      // valor con el que inicializar
        bool EmitZeroDirective  // si usar ".zero N" o bien ".quad/VALUE"
    );
}