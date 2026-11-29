using System.Security.Cryptography;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Trusted-host, in-process replay evidence, not an invocation grant or
/// a durable interchange format. Never expose this object to the guest.</summary>
public sealed class ConfidentialReplayReceipt
{
    internal ConfidentialReplayReceipt(byte[] configuration, PortableTemporalSnapshot? snapshot,
        ConfidentialInvocationResult result)
    {
        Configuration = configuration.ToArray();
        Journal = Array.AsReadOnly(snapshot?.Journal.ToArray() ?? []);
        OutcomeDigest = Digest(snapshot, result);
    }

    internal byte[] Configuration { get; }
    internal IReadOnlyList<PortableJournalEntry> Journal { get; }
    internal byte[] OutcomeDigest { get; }

    internal static byte[] Digest(PortableTemporalSnapshot? snapshot, ConfidentialInvocationResult result)
    {
        // The coordinator snapshot intentionally normalizes session-local identities.
        // This encoding is version-local reference evidence, not a portable wire ABI.
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { Snapshot = snapshot, Result = result });
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public sealed record ConfidentialRecordedInvocation(ConfidentialInvocationResult Result, ConfidentialReplayReceipt Receipt);

/// <summary>Opaque trusted-host receipt for an ordered batch. Not a grant,
 /// a portable wire format or evidence of present-day authorization.</summary>
public sealed class ConfidentialBatchReplayReceipt
{
    internal ConfidentialBatchReplayReceipt(byte[] configuration, PortableTemporalSnapshot? snapshot,
        IReadOnlyList<ConfidentialInvocationResult> results)
    {
        Configuration = configuration.ToArray();
        Journal = Array.AsReadOnly(snapshot?.Journal.ToArray() ?? []);
        OutcomeDigest = Digest(snapshot, results);
    }

    internal byte[] Configuration { get; }
    internal IReadOnlyList<PortableJournalEntry> Journal { get; }
    internal byte[] OutcomeDigest { get; }

    internal static byte[] Digest(PortableTemporalSnapshot? snapshot,
        IReadOnlyList<ConfidentialInvocationResult> results)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Domain = "UBYTEC-CONFIDENTIAL-BATCH-OUTCOME-V0",
            Snapshot = snapshot,
            Results = results.ToArray()
        });
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public sealed record ConfidentialRecordedBatch(IReadOnlyList<ConfidentialInvocationResult> Results,
    ConfidentialBatchReplayReceipt Receipt);
