using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Opaque, domain-indexed designator of a shared individual.
/// Medium is the admitted dynamic medium witness; Domain is the nominal
/// endpoint binder. Neither conveys read, write or delegation authority.
/// Only the temporal adapter resolves this operand against its slot table.</summary>
internal sealed record PortableMediumDesignation(Guid Medium, PortableSharedLocationId Location,
    EntityDomain.CommonMedium Domain, PrimitiveType Primitive = PrimitiveType.UInt64);
internal readonly record struct PortableTypedMediumSlot(PortableSharedLocationId Location, Guid? DomainBinder, Guid Medium, PrimitiveType Primitive = PrimitiveType.UInt64);
