using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Operations;

/// <summary>
/// Plans nonoverlapping activation-owned storage relative to a frame base.
/// Offsets satisfy the requested alignment relative to that base; a backend
/// must separately guarantee the actual base alignment before using regions.
/// Existing scalar bindings keep their eight-byte ABI slots.
/// The planner describes offsets only: it does not allocate or initialize
/// storage or make its addresses escape the activation.
/// </summary>
internal sealed class ActivationStorageLayout
{
    private int used;
    internal int UsedBytes => used;
    internal int FrameSize => Align(used, 16);

    internal static int ArgumentOffset(int count, int index)
    {
        if (count < 0 || index < 0 || index >= count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return checked(16 + (count - 1 - index) * 8);
    }

    // For a contiguous bank of legacy cells, without intervening regions.
    internal static int CellOffset(int index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        return checked(-8 * (index + 1));
    }

    internal int ReserveCell() => Reserve(8, 8);

    internal StackBinding ReserveBinding(string name, Ubytec.Language.Syntax.TypeSystem.Types.UType type,
        bool readOnly = false) =>
        new(name, type, ReserveCell(), readOnly);

    internal StackBinding ReserveBinding(string name, StaticStorageLayout layout, bool readOnly = false)
    {
        // The existing stack ABI guarantees eight-byte base alignment, not
        // sixteen-byte alignment at every call site.
        if (layout.Alignment > 8)
            throw new ArgumentOutOfRangeException(nameof(layout),
                "Activation region requires stronger alignment than the cell ABI guarantees.");
        return new(name, layout.Type, ReserveRegion(layout), readOnly)
        {
            Region = layout
        };
    }

    internal int ReserveRegion(StaticStorageLayout layout) =>
        Reserve(checked((int)layout.Size), checked((int)layout.Alignment));

    private int Reserve(int size, int alignment)
    {
        if (size <= 0 || alignment <= 0 || alignment > 16 ||
            (alignment & (alignment - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(alignment),
                "Inline storage must fit the frame alignment contract.");
        int end = Align(checked(used + size), alignment);
        // Reject layouts whose final aligned frame size is not representable.
        _ = Align(end, 16);
        used = end;
        return -end;
    }

    private static int Align(int value, int alignment)
    {
        int remainder = value & (alignment - 1);
        return remainder == 0 ? value : checked(value + (alignment - remainder));
    }
}
