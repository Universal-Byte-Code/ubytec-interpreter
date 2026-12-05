using Ubytec.Language.HighLevel;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Nominal declaration visibility is not a storage or runtime
/// authority grant. Facts must originate from admitted code ownership,
/// never from a guest-supplied owner annotation.</summary>
internal static class PortableNominalVisibility
{
    internal static ContextAccessDecision Evaluate(TypeModifiers modifiers,
        NominalTypeIdentity memberOwner, NominalTypeIdentity? callerOwner,
        string? callerAuthority, string? callerModule, string? callerVersion)
    {
        if ((modifiers & ~DeclarationModifiers.Visibility) != 0)
            return ContextAccessDecision.Denied;
        bool? sameModule = callerAuthority is null || callerModule is null || callerVersion is null
            ? null : callerAuthority == memberOwner.Authority &&
                callerModule == memberOwner.Module && callerVersion == memberOwner.Version;
        // A contradictory caller owner is not evidence even if it matches
        // the member's UUID. All parts of the admitted residence must agree.
        if (callerOwner is not null &&
            (callerOwner.Authority != callerAuthority || callerOwner.Module != callerModule ||
             callerOwner.Version != callerVersion))
            return ContextAccessDecision.Denied;
        bool? sameOwner = callerOwner is null ? null : callerOwner == memberOwner;
        return ContextualAccess.EvaluateVisibility(modifiers,
            new(SameModule: sameModule, SameOwner: sameOwner, DerivedOwner: false));
    }

    internal static bool RequiresOwnedAdmission(TypeModifiers modifiers) =>
        modifiers is TypeModifiers.Private or TypeModifiers.Protected;

    // Unowned execution remains limited to the public/internal profile.
    internal static bool AdmittedClosedMember(TypeModifiers modifiers) =>
        modifiers is TypeModifiers.None or TypeModifiers.Public or TypeModifiers.Internal;
}
