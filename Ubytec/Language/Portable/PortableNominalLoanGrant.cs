using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Portable;

/// <summary>Host-selected, exact-image contextual loan authorization.
/// Function and Pc identify the caller instruction; Argument identifies
/// one callee parameter. Access is a ceiling, not a runtime right.
/// Actual component identity, lifetime and rights are checked by the
/// existing RuntimeEntityAuthority loan bank on every activation.</summary>
internal readonly record struct PortableNominalLoanGrant(int Function, int Pc, int Argument, PortableLoanAccess Access);

/// <summary>Source-level request, resolved by trusted lowering to an
/// exact CALL argument. The host chooses whether the named authority
/// can authorize this subject and destination. Not executable authority.</summary>
internal sealed record PortableNominalLoanRequest(int Function, int Pc, int Callee, int Argument,
    string Authority, EntityType Subject, string CallerName, string CalleeName);

/// <summary>Authority to expose a descendant of one specific argument
/// at one exact return instruction. No dynamic rights are granted.</summary>
internal readonly record struct PortableNominalReturnGrant(int Function, int Pc, int Argument);

internal sealed record PortableNominalReturnRequest(int Function, int Pc,
    string Authority, EntityType Subject, string FunctionName);

// A capability slot is scoped to the normalized caller function. Its name
// never acts as a bearer token. A slot may authorize several exact sites,
// each with its independently verified effects and permitted origins.
internal enum PortableNominalCapabilityKind { Loan, Exposure }

internal sealed record PortableNominalCapabilityUse(int Function, int Pc,
    string Name, PortableNominalCapabilityKind Kind, EntityType Subject);

// A host-selected exact CALL edge binds an already admitted destination
// slot to the live authority of the immediate caller. No new site grant.
internal sealed record PortableNominalCapabilityDelegation(int Caller, int Pc,
    string ParentName, int Callee, string ChildName, PortableLoanAccess? Limit = null);
