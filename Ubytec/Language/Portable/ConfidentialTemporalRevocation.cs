namespace Ubytec.Language.Portable;

/// <summary>Monotonic revocation flags for protected declarations.</summary>
[Flags]
public enum ConfidentialRevocationKind : byte
{
    /// <summary>No revocation flags.</summary>
    None = 0,
    /// <summary>Deny new activations.</summary>
    NewActivations = 1,
    /// <summary>Deny new protected residences.</summary>
    NewResidences = 2,
    /// <summary>Abort active protected execution according to the schedule.</summary>
    AbortActive = 4
}

/// <summary>Trusted host input scoped to one invocation's logical rounds.
/// Revocation is monotonic. Round zero is root admission.</summary>
[CLSCompliant(false)]
public readonly record struct ConfidentialRevocation(Guid DeclarationId, ulong EffectiveRound,
    ConfidentialRevocationKind Kind);

/// <summary>Host request polled at a committed round boundary, effective at the next round.</summary>
public readonly record struct ConfidentialRevocationRequest(Guid DeclarationId, ConfidentialRevocationKind Kind);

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
            Apply(slot, rule.EffectiveRound, rule.Kind);
        }
    }

    internal static bool ValidKind(ConfidentialRevocationKind kind) =>
        kind != ConfidentialRevocationKind.None &&
        (kind & ~(ConfidentialRevocationKind.NewActivations | ConfidentialRevocationKind.NewResidences |
            ConfidentialRevocationKind.AbortActive)) == 0;

    // Only the coordinator's admission path mutates the live schedule.
    internal void Apply(uint slot, ulong round, ConfidentialRevocationKind kind)
    {
        if (!ValidKind(kind)) throw new InvalidDataException("Invalid revocation flags.");
        var prior = rules.GetValueOrDefault(slot);
        ulong? Earlier(ulong? current, ConfidentialRevocationKind flag) =>
            (kind & flag) == 0 ? current : current is ulong old ? Math.Min(old, round) : round;
        rules[slot] = (Earlier(prior.Activations, ConfidentialRevocationKind.NewActivations),
            Earlier(prior.Residences, ConfidentialRevocationKind.NewResidences),
            Earlier(prior.Abort, ConfidentialRevocationKind.AbortActive));
    }

    internal static ulong Encode(uint slot, ConfidentialRevocationKind kind) =>
        ((ulong)kind << 32) | slot;
    internal static (uint Slot, ConfidentialRevocationKind Kind) Decode(ulong value)
    {
        if (value >> 40 != 0 || !ValidKind((ConfidentialRevocationKind)(value >> 32)))
            throw new InvalidDataException("Invalid confidential admission encoding.");
        return (unchecked((uint)value), (ConfidentialRevocationKind)(value >> 32));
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
