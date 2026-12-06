using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Opaque, domain-indexed designator of a shared individual.
/// Medium is the admitted dynamic medium witness; Domain is the nominal
/// endpoint binder. Neither conveys read, write or delegation authority.
/// Only the temporal adapter resolves this operand against its slot table.</summary>
internal record PortableMediumDesignation(Guid Medium, PortableSharedLocationId Location,
    EntityDomain.CommonMedium Domain, PrimitiveType Primitive = PrimitiveType.UInt64)
{
    internal virtual EntityType.Designation DescribeType() => new(EntityType.Of(Primitive), Domain);
    internal bool IsScalar => GetType() == typeof(PortableMediumDesignation);
}

/// <summary>Same opaque medium operand category, with exact aggregate
/// content type instead of a scalar primitive. Default is a non-scalar
/// sentinel only; no scalar execution path may evaluate this variant.</summary>
internal sealed record PortableAggregateDesignation(Guid Medium, PortableSharedLocationId Location,
    EntityDomain.CommonMedium Domain, string Contract)
    : PortableMediumDesignation(Medium, Location, Domain, PrimitiveType.Default)
{
    internal override EntityType.Designation DescribeType() => new(new EntityType.Aggregate(Contract), Domain);
}
internal readonly record struct PortableTypedMediumSlot(PortableSharedLocationId Location, Guid? DomainBinder, Guid Medium, PrimitiveType Primitive = PrimitiveType.UInt64);
