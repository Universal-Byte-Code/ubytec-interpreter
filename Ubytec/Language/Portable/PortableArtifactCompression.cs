namespace Ubytec.Language.Portable;

/// <summary>Distribution-codec boundary outside the canonical executable
/// formats. V0 intentionally passes through exact owned bytes. It is not
/// executable admission, confidentiality classification or a compressor.
/// Future Zubytec framing belongs here, not in the UBCM/UBCO verifier.
/// </summary>
public static class PortableArtifactCompression
{
    /// <summary>Prepare an already serialized, distributable artifact.
    /// Input must contain only public bytes or already sealed ciphertext.
    /// Never pass an unsealed confidential compilation image here.
    /// V0 returns the original array without allocation.</summary>
    public static byte[] EncodeDistribution(byte[] canonicalArtifact)
    {
        ArgumentNullException.ThrowIfNull(canonicalArtifact);
        return canonicalArtifact;
    }

    /// <summary>Restore exact canonical bytes before verification, linking
    /// or execution. V0 is identity; the caller must still verify the
    /// resulting artifact. A future wrapper must authenticate its framing,
    /// bound expanded size and reject unknown versions without fallback.</summary>
    public static byte[] DecodeDistribution(byte[] distributedArtifact)
    {
        ArgumentNullException.ThrowIfNull(distributedArtifact);
        return distributedArtifact;
    }

    // Private codec boundary: borrowed original bytes, before UBCE
    // encryption. Never share dictionaries with distribution codecs or
    // another protection domain. A future frame must be versioned and
    // authenticated; allocate bounded protected scratch and erase it on
    // all exits. V0 has no framing change, allocation or size change.
    internal static ReadOnlySpan<byte> EncodeProtectedV0(ReadOnlySpan<byte> original) => original;

    // Called only after authenticated decryption. Preserve ownership
    // and the selected memory policy. Future decoding must reconstruct
    // the exact original in protected memory before semantic admission.
    internal static ConfidentialPlaintextBuffer DecodeProtectedV0(ConfidentialPlaintextBuffer authenticated) =>
        authenticated;
}
