namespace Ubytec.Language.Portable;

/// <summary>Host-selected, exact-image contextual loan authorization.
/// Function and Pc identify the caller instruction; Argument identifies
/// one callee parameter. Access is a ceiling, not a runtime right.
/// Actual component identity, lifetime and rights are checked by the
/// existing RuntimeEntityAuthority loan bank on every activation.</summary>
internal readonly record struct PortableNominalLoanGrant(int Function, int Pc, int Argument, PortableLoanAccess Access);
