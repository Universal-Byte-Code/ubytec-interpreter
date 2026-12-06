namespace Ubytec.Language.Syntax.Scopes;

/// <summary>Lookup outcome. Ambiguity is distinct from absence and never returns a candidate.</summary>
internal enum SymbolResolutionStatus { Missing, Found, Ambiguous }

/// <summary>Identity and declaring owner of a selected symbol. Not an access grant.</summary>
internal readonly record struct OwnedSymbol<TOwner, T>(TOwner Owner, T Target);

/// <summary>Shared name lookup mechanics. Callers select owner visibility, name comparers,
/// identity representation, and resolution policy. No operation grants authority.</summary>
internal static class LexicalLookup
{
    /// <summary>Exact owner; no implicit fallback.</summary>
    internal static bool TryResolveExact<T>(IReadOnlyDictionary<string, T> owner, string name, out T target)
    {
        if (owner.TryGetValue(name, out var value))
        {
            target = value;
            return true;
        }
        target = default!;
        return false;
    }

    /// <summary>Nearest owner wins. The caller supplies an ordered lexical owner chain.</summary>
    internal static bool TryResolve<T>(IEnumerable<IReadOnlyDictionary<string, T>> owners, string name, out T target)
    {
        foreach (var owner in owners)
            if (TryResolveExact(owner, name, out target))
                return true;
        target = default!;
        return false;
    }

    /// <summary>Nearest owner lookup retaining declaration provenance. Selection does not
    /// evaluate access; a denied selected declaration must not fall back to an ancestor.</summary>
    internal static bool TryResolveOwned<TOwner, T>(
        IEnumerable<TOwner> owners, Func<TOwner, IReadOnlyDictionary<string, T>> symbols,
        string name, out OwnedSymbol<TOwner, T> result)
    {
        foreach (var owner in owners)
            if (TryResolveExact(symbols(owner), name, out var target))
            {
                result = new(owner, target);
                return true;
            }
        result = default;
        return false;
    }

    /// <summary>Exact named owner, with no fallback to other namespaces.</summary>
    internal static bool TryResolveQualified<T>(IReadOnlyDictionary<string, Dictionary<string, T>> owners,
        string owner, string name, out T target)
    {
        if (owners.TryGetValue(owner, out var symbols))
            return TryResolveExact(symbols, name, out target);
        target = default!;
        return false;
    }

    /// <summary>Unordered visible peers must have exactly one matching owner.
    /// Repeated visibility of one owner is not ambiguity; distinct owners are,
    /// even if their values compare equal. Owner identifiers are ordinal.</summary>
    internal static SymbolResolutionStatus ResolveUnique<T>(IReadOnlyDictionary<string, Dictionary<string, T>> owners,
        IEnumerable<string> visibleOwners, string name, out T target)
    {
        target = default!;
        bool found = false;
        foreach (string owner in visibleOwners.Distinct(StringComparer.Ordinal))
        {
            if (!TryResolveQualified(owners, owner, name, out var candidate)) continue;
            if (found)
            {
                target = default!;
                return SymbolResolutionStatus.Ambiguous;
            }
            target = candidate;
            found = true;
        }
        return found ? SymbolResolutionStatus.Found : SymbolResolutionStatus.Missing;
    }
}
