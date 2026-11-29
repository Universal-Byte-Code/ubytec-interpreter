namespace Ubytec.Language.Syntax.Scopes;

/// <summary>Static relationship required by an access operation. These policies are
/// not source modifier definitions and do not grant runtime authority.</summary>
internal enum ContextAccessRule { LexicalDeclaration, OwnFrame, SameModule, ExactOwner }

internal enum ContextAccessDecision { Allowed, Denied, Unestablished }

/// <summary>Independently established static relationship facts. Null means not established,
/// not false. The caller derives facts from its trusted context topology, never guest claims.</summary>
internal readonly record struct ContextAccessFacts(
    bool? InLexicalOwner = null,
    bool? SameFrame = null,
    bool? SameModule = null,
    bool? SameOwner = null);

/// <summary>Static access decisions independent of symbol selection and dynamic admission.</summary>
internal static class ContextualAccess
{
    internal static ContextAccessDecision Evaluate(ContextAccessRule rule, ContextAccessFacts facts)
    {
        bool? satisfied = rule switch
        {
            ContextAccessRule.LexicalDeclaration => facts.InLexicalOwner,
            ContextAccessRule.OwnFrame => facts.SameFrame,
            ContextAccessRule.SameModule => facts.SameModule,
            ContextAccessRule.ExactOwner => facts.SameOwner,
            _ => null
        };
        return satisfied switch
        {
            true => ContextAccessDecision.Allowed,
            false => ContextAccessDecision.Denied,
            null => ContextAccessDecision.Unestablished
        };
    }

    /// <summary>Neither an unknown relationship nor a denied relationship admits access.</summary>
    internal static bool Allows(ContextAccessRule rule, ContextAccessFacts facts) =>
        Evaluate(rule, facts) == ContextAccessDecision.Allowed;
}
