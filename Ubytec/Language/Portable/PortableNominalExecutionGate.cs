namespace Ubytec.Language.Portable;

/// <summary>Restricted contracts cannot execute through the unowned
/// serial, temporal, linked or direct-plan entry paths. Only the private
/// core entry from exact-image owned admission may bypass this check.</summary>
internal static class PortableNominalExecutionGate
{
    internal static void RequireUnowned(IReadOnlyList<PortableTypedFunction> functions,
        IReadOnlyList<PortableAggregateContract>? descriptors = null)
    {
        if (descriptors?.Any(c => c.RequiresOwnedAdmission) == true ||
            functions.Any(f => f.RequiresOwnedAuthority || f.Code.Any(i => i.Operation is PortableTypedOperation.Surrender or PortableTypedOperation.CapabilityActive || i.AggregateContract?.RequiresOwnedAdmission == true)))
            throw new InvalidDataException("Restricted nominal content requires owned module admission.");
    }
}
