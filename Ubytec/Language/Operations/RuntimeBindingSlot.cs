namespace Ubytec.Language.Operations;

/// <summary>Storage of an operand independent of identity, type, and access
/// policy. Empty is not zero or a null designation. The value-type slot can
/// be copied into a private speculative frame without changing the live slot.
/// The owner determines whether a particular update is admissible.</summary>
internal struct RuntimeBindingSlot<T>
{
    private T value;
    internal bool Initialized { get; private set; }

    internal bool TryRead(out T result)
    {
        result = value;
        return Initialized;
    }

    internal void Set(T next)
    {
        ArgumentNullException.ThrowIfNull(next);
        value = next;
        Initialized = true;
    }
}
