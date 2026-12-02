namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    /// <summary>Inventory only, not deletion authorization. Each retained
    /// root must be authenticated and admitted by its owner. Requires
    /// exclusive custody of the shared provider. The caller must inventory
    /// every retained root (including durable roots and active readers)
    /// before sealing the scratch index and retiring known candidates.</summary>
    internal static void MarkClassifiedPublicPages(CustodiedJournalBlockStore store,
        Guid session, PublicPagePin pin, JournalLiveReferenceIndex live)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pin);
        ArgumentNullException.ThrowIfNull(live);
        store.RequireSweep();
        live.Inventory(() =>
        {
            if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
            // Bound temporary memory by the strictly decreasing height;
            // do not reconstruct an entire managed boundary or maintain
            // an unbounded visited set. Memoization by page alone would
            // be unsound: different slots can lead to different pages.
            byte[] Load(PublicPagePin current)
            {
                int count = ValidatePagePin(current);
                var bytes = store.ReadPublic(current.Page, data =>
                {
                    ValidatePage(data, session, current, count);
                    return data.ToArray();
                });
                live.Mark(current.Page);
                return bytes;
            }

            PageRegion Walk(PublicPagePin current, byte[] page, PageRegion? parent, bool right)
            {
                var region = DecodePageRegion(page, current);
                if (parent is { } p) RequirePageChild(p, region, right);
                if (region.Kind != 2) return region;

                PageRegion Child(PublicPagePin child, bool side)
                {
                    if (SamePage(current.Page, child.Page))
                    {
                        if (child.Slot >= current.Slot)
                            throw new InvalidDataException("Invalid same-page causal child slot.");
                        return Walk(child, page, region, side);
                    }
                    return Walk(child, Load(child), region, side);
                }

                var left = Child(region.Left!, false);
                var other = Child(region.Right!, true);
                if (left.Kind == 1 && other.Kind == 1 &&
                    left.Height == region.Height - 1 && other.Height == region.Height - 1 &&
                    left.Counter == other.Counter)
                    throw new InvalidDataException("Noncanonical causal page branch.");
                return region;
            }

            _ = Walk(pin, Load(pin), null, false);
        });
    }
}
