using System.Security;

namespace Ubytec.Language.Portable;

/// <summary>One ordered observation. Order always contains the public
/// structural projection; Payload is present only when this observer has
/// authority to read that event. Disclosure never changes event visibility.</summary>
public sealed record PortableEventObservation(PortableOrderedEvent Order, PortablePublishedEvent? Payload);

/// <summary>Trusted-host authority over an immutable committed ledger prefix.
/// The authority is not itself a guest capability. Grant decisions are made
/// by the host; no identities, dependency edges or invocation grants imply
/// permission to observe a secret payload. This is in-process mediation,
/// not isolation from the host, reflection or already disclosed data.</summary>
public sealed class PortableEventObservationAuthority
{
    private readonly PortablePublishedEvent[] events;
    private readonly Dictionary<PortableRuntimeEventId, PortablePublishedEvent> byId;
    private readonly IReadOnlyList<PortableOrderedEvent> publicTimeline;

    internal PortableEventObservationAuthority(IReadOnlyList<PortablePublishedEvent> committed)
    {
        events = committed.ToArray();
        byId = events.ToDictionary(e => e.Id);
        publicTimeline = Array.AsReadOnly(events.Select(e => e.ProjectPublic()).ToArray());
    }

    public IReadOnlyList<PortableOrderedEvent> PublicTimeline => publicTimeline;

    /// <summary>Issue a read-only bearer capability for an exact set of
    /// already committed secret event identities in this prefix.
    /// Public payloads are implicitly visible. No future or transitive grant.</summary>
    public PortableEventObservationCapability Issue(IEnumerable<PortableRuntimeEventId> secretEvents)
    {
        ArgumentNullException.ThrowIfNull(secretEvents);
        var allowed = new HashSet<PortableRuntimeEventId>();
        int requested = 0;
        foreach (var id in secretEvents)
        {
            if (requested++ >= events.Length ||
                !byId.TryGetValue(id, out var e) || e.Visibility != PortableEventVisibility.Secret ||
                !allowed.Add(id))
                throw new SecurityException("Invalid event observation grant.");
        }
        return new PortableEventObservationCapability(this, allowed);
    }

    /// <summary>Revokes future reads using this capability, not observations
    /// which have already been delivered. Other grants are independent.</summary>
    public void Revoke(PortableEventObservationCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        capability.Revoke(this);
    }

    internal PortablePublishedEvent Read(PortableRuntimeEventId id, HashSet<PortableRuntimeEventId> allowed)
    {
        if (!byId.TryGetValue(id, out var e) ||
            e.Visibility == PortableEventVisibility.Secret && !allowed.Contains(id))
            throw new SecurityException("Event observation not authorized.");
        return e;
    }

    internal IReadOnlyList<PortableEventObservation> Project(HashSet<PortableRuntimeEventId> allowed)
    {
        var result = new PortableEventObservation[events.Length];
        for (int i = 0; i < events.Length; i++)
        {
            var e = events[i];
            result[i] = new(publicTimeline[i],
                e.Visibility == PortableEventVisibility.Public || allowed.Contains(e.Id) ? e : null);
        }
        return Array.AsReadOnly(result);
    }
}

/// <summary>Opaque, revocable, read-only host bearer capability. It cannot
/// issue grants, delegate, mutate the ledger or access another snapshot.
/// Keep the issuer outside the observer's trust domain.</summary>
public sealed class PortableEventObservationCapability
{
    private readonly PortableEventObservationAuthority issuer;
    private readonly HashSet<PortableRuntimeEventId> allowed;
    private readonly object gate = new();
    private bool revoked;

    internal PortableEventObservationCapability(PortableEventObservationAuthority issuer,
        HashSet<PortableRuntimeEventId> allowed)
    {
        this.issuer = issuer;
        this.allowed = new(allowed);
    }

    private void RequireActive()
    {
        if (revoked) throw new SecurityException("Event observation capability revoked.");
    }

    public PortablePublishedEvent Read(PortableRuntimeEventId id)
    {
        lock (gate)
        {
            RequireActive();
            return issuer.Read(id, allowed);
        }
    }

    public IReadOnlyList<PortableEventObservation> ProjectTimeline()
    {
        lock (gate)
        {
            RequireActive();
            return issuer.Project(allowed);
        }
    }

    internal void Revoke(PortableEventObservationAuthority authority)
    {
        lock (gate)
        {
            if (!ReferenceEquals(issuer, authority))
                throw new SecurityException("Foreign event observation capability.");
            revoked = true;
            allowed.Clear();
        }
    }
}
