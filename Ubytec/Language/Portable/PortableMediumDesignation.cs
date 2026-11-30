using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Portable;

/// <summary>Opaque, domain-indexed designator of a shared individual.
/// Medium is the admitted dynamic medium witness; Domain is the nominal
/// endpoint binder. Neither conveys read, write or delegation authority.
/// Only the temporal adapter resolves this operand against its slot table.</summary>
internal sealed record PortableMediumDesignation(Guid Medium, PortableSharedLocationId Location,
    EntityDomain.CommonMedium Domain);
internal readonly record struct PortableTypedMediumSlot(PortableSharedLocationId Location, Guid? DomainBinder, Guid Medium);
