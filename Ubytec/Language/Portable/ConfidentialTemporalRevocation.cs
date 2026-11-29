namespace Ubytec.Language.Portable;

[Flags]
public enum ConfidentialRevocationKind : byte
{
    None = 0,
    NewActivations = 1,
    NewResidences = 2,
    AbortActive = 4
}

/// <summary>Trusted host input scoped to one invocation's logical rounds.
/// Revocation is monotonic. Round zero is root admission.</summary>
public readonly record struct ConfidentialRevocation(Guid DeclarationId, ulong EffectiveRound,
    ConfidentialRevocationKind Kind);

internal sealed class ConfidentialRevocationSchedule
{
    private readonly Dictionary<uint, (ulong? Activations, ulong? Residences, ulong? Abort)> rules = new();

    internal ConfidentialRevocationSchedule(IEnumerable<ConfidentialRevocation> input,
        IReadOnlyDictionary<Guid, uint> slots, IReadOnlySet<uint> protectedSlots)
    {
        foreach (var rule in input)
        {
            if (!slots.TryGetValue(rule.DeclarationId, out uint slot) || !protectedSlots.Contains(slot) ||
                rule.Kind == ConfidentialRevocationKind.None ||
                (rule.Kind & ~(ConfidentialRevocationKind.NewActivations |
                    ConfidentialRevocationKind.NewResidences | ConfidentialRevocationKind.AbortActive)) != 0)
                throw new System.Security.Cryptography.CryptographicException("Invalid temporal revocation.");
            var prior = rules.GetValueOrDefault(slot);
            ulong? Earlier(ulong? current, ConfidentialRevocationKind flag) =>
                (rule.Kind & flag) == 0 ? current :
                current is ulong old ? Math.Min(old, rule.EffectiveRound) : rule.EffectiveRound;
            rules[slot] = (Earlier(prior.Activations, ConfidentialRevocationKind.NewActivations),
                Earlier(prior.Residences, ConfidentialRevocationKind.NewResidences),
                Earlier(prior.Abort, ConfidentialRevocationKind.AbortActive));
        }
    }

    internal bool BlocksActivation(uint slot, ulong round, bool resident)
    {
        var rule = rules.GetValueOrDefault(slot);
        return Effective(rule.Activations, round) || Effective(rule.Abort, round) ||
            !resident && Effective(rule.Residences, round);
    }

    internal bool Aborts(uint slot, ulong round) => Effective(rules.GetValueOrDefault(slot).Abort, round);
    private static bool Effective(ulong? at, ulong round) => at is ulong value && value <= round;
}
