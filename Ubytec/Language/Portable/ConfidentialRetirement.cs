namespace Ubytec.Language.Portable;

/// <summary>Serial retirement across independent owners. A failed cleanup
/// cannot suppress later cleanup; the caller must not return a successful
/// execution if any retirement fails. Not used on finalizer threads.</summary>
internal sealed class ConfidentialRetirement
{
    private List<Exception>? errors;
    internal bool Failed => errors is not null;

    internal void Attempt(Action action)
    {
        try { action(); }
        catch (Exception error) { (errors ??= new()).Add(error); }
    }

    internal void Dispose(IDisposable? owner)
    {
        if (owner is not null) Attempt(owner.Dispose);
    }

    internal void ThrowIfFailed(Exception? primary = null)
    {
        if (errors is null) return;
        if (primary is not null) errors.Insert(0, primary);
        throw new AggregateException("Confidential retirement failed.", errors);
    }
}
