using System.Security;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>One ordered observation. Order always contains the public
/// structural projection; Payload is present only when this observer has
/// authority to read that event. Disclosure never changes event visibility.</summary>
[CLSCompliant(false)]
public sealed record PortableEventObservation(PortableOrderedEvent Order, PortablePublishedEvent? Payload);

/// <summary>Trusted-host authority over an immutable committed ledger prefix.
/// The authority is not itself a guest capability. Grant decisions are made
/// by the host; no identities, dependency edges or invocation grants imply
/// permission to observe a secret payload. This is in-process mediation,
/// not isolation from the host, reflection or already disclosed data.</summary>
public sealed class PortableEventObservationAuthority : IDisposable
{
    private readonly Dictionary<PortableRuntimeEventId, int> byId;
    private readonly IReadOnlyList<PortableOrderedEvent> publicTimeline;
    private readonly PortableEncryptedEventPayload?[] encrypted;
    private readonly AesGcm? cipher;
    private readonly object gate = new();
    private bool disposed;

    internal PortableEventObservationAuthority(IReadOnlyList<PortablePublishedEvent> committed)
    {
        var order = new PortableOrderedEvent[committed.Count];
        encrypted = new PortableEncryptedEventPayload?[committed.Count];
        byId = new Dictionary<PortableRuntimeEventId, int>(committed.Count);
        Span<byte> key = stackalloc byte[32];
        try
        {
            if (committed.Any(e => e.Visibility == PortableEventVisibility.Secret))
            {
                RandomNumberGenerator.Fill(key);
                cipher = new AesGcm(key, 16);
            }
            for (int i = 0; i < committed.Count; i++)
            {
                var e = committed[i];
                // Own the dependency list even when the publisher supplied a
                // mutable host collection.
                if (e.Effect is { } effect)
                    e = e with { Effect = effect with { Dependencies = Array.AsReadOnly(effect.Dependencies.ToArray()) } };
                order[i] = e.ProjectPublic();
                byId.Add(e.Id, i);
                if (e.Visibility == PortableEventVisibility.Secret)
                    encrypted[i] = PortableEncryptedEventPayload.Seal(cipher!, e, order[i], checked((ulong)i + 1));
            }
            publicTimeline = Array.AsReadOnly(order);
        }
        catch { cipher?.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Public structural event timeline without secret payloads.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<PortableOrderedEvent> PublicTimeline => publicTimeline;

    private void RequireActive()
    {
        if (disposed) throw new SecurityException("Event observation authority retired.");
    }

    /// <summary>Issue a read-only bearer capability for an exact set of
    /// already committed secret event identities in this prefix.
    /// Public payloads are implicitly visible. No future or transitive grant.</summary>
    [CLSCompliant(false)]
    public PortableEventObservationCapability Issue(IEnumerable<PortableRuntimeEventId> secretEvents)
    {
        ArgumentNullException.ThrowIfNull(secretEvents);
        lock (gate)
        {
            RequireActive();
            var allowed = new HashSet<PortableRuntimeEventId>();
            int requested = 0;
            foreach (var id in secretEvents)
            {
                if (requested++ >= publicTimeline.Count ||
                    !byId.TryGetValue(id, out int i) || publicTimeline[i].Visibility != PortableEventVisibility.Secret ||
                    !allowed.Add(id))
                    throw new SecurityException("Invalid event observation grant.");
            }
            return new PortableEventObservationCapability(this, allowed);
        }
    }

    /// <summary>Revokes future reads using this capability, not observations
    /// which have already been delivered. Other grants are independent.</summary>
    public void Revoke(PortableEventObservationCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        capability.Revoke(this);
    }

    private PortablePublishedEvent Open(int i) => publicTimeline[i].PublicEvent ??
        encrypted[i]!.Open(cipher!, publicTimeline[i]);

    internal PortablePublishedEvent Read(PortableRuntimeEventId id, HashSet<PortableRuntimeEventId> allowed)
    {
        lock (gate)
        {
            RequireActive();
            if (!byId.TryGetValue(id, out int i) ||
                publicTimeline[i].Visibility == PortableEventVisibility.Secret && !allowed.Contains(id))
                throw new SecurityException("Event observation not authorized.");
            return Open(i);
        }
    }

    internal IReadOnlyList<PortableEventObservation> Project(HashSet<PortableRuntimeEventId> allowed)
    {
        lock (gate)
        {
            RequireActive();
            var result = new PortableEventObservation[publicTimeline.Count];
            for (int i = 0; i < result.Length; i++)
            {
                var order = publicTimeline[i];
                result[i] = new(order,
                    order.Visibility == PortableEventVisibility.Public || allowed.Contains(order.Id) ? Open(i) : null);
            }
            return Array.AsReadOnly(result);
        }
    }

    /// <summary>Retire the snapshot key and all future payload observation.
    /// Already disclosed objects and public causal structure are unaffected.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cipher?.Dispose();
            Array.Clear(encrypted);
        }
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

    /// <summary>Read an event through this capability, subject to its scope and revocation.</summary>
    [CLSCompliant(false)]
    public PortablePublishedEvent Read(PortableRuntimeEventId id)
    {
        lock (gate)
        {
            RequireActive();
            return issuer.Read(id, allowed);
        }
    }

    /// <summary>Project the timeline with payload access limited by this capability.</summary>
    [CLSCompliant(false)]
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
