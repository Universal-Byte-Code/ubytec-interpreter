namespace Ubytec.Language.Syntax.Scopes;

/// <summary>Nearest-owner name lookup. The caller chooses the visible owner
/// chain; the lookup never grants storage access or crosses an activation.</summary>
internal static class LexicalLookup
{
    internal static bool TryResolve<T>(IEnumerable<IReadOnlyDictionary<string, T>> owners, string name, out T target)
    {
        foreach (var owner in owners)
            if (owner.TryGetValue(name, out var value))
            {
                target = value;
                return true;
            }
        target = default!;
        return false;
    }
}
