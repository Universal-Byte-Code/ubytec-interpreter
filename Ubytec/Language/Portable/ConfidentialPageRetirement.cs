namespace Ubytec.Language.Portable;

/// <summary>One retirement policy shared by real page mappings and
/// deterministic failure-injection tests. Native adapters return zero for
/// success and a nonzero OS error otherwise. No callback may throw.
/// A failed restore must not be followed by an erase or explicit unlock.
/// </summary>
internal static class ConfidentialPageRetirement
{
    internal readonly record struct Result(int RestoreError, bool Erased,
        int UnlockError, int ReleaseError, int QuarantineError, bool UnlockAttempted,
        bool QuarantineAttempted)
    {
        internal bool Success => RestoreError == 0 && UnlockError == 0 && ReleaseError == 0;
    }

    internal static Result Run(bool writable, bool readOnly, bool locked,
        Func<int> restore, Action erase, Func<int> unlock, Func<int> release, Func<int> quarantine)
    {
        int restoreError = readOnly ? restore() : 0;
        bool erased = writable && restoreError == 0;
        if (erased) erase();
        bool unlockAttempted = locked && erased;
        int unlockError = unlockAttempted ? unlock() : 0;
        // Release always runs, even if restore or unlock fails. A successful
        // unmap also releases a retained lock.
        int releaseError = release();
        bool quarantineAttempted = releaseError != 0;
        int quarantineError = quarantineAttempted ? quarantine() : 0;
        return new(restoreError, erased, unlockError, releaseError, quarantineError,
            unlockAttempted, quarantineAttempted);
    }
}
