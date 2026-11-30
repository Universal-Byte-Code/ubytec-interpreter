using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Static namespace of declared individuals, independent of
/// per-process resolution grants and dynamic identities. A source
/// expression selects a declaration; topology and runtime admit access.</summary>
internal sealed class PortableSourceMediumEnvironment
{
    internal sealed record Individual(int Slot, PortableEntityTypeEntry Type, PortableAggregateContract? Contract = null);
    private readonly Dictionary<(string Medium, string Name), Individual> individuals = new();
    private readonly HashSet<string> namespaces = new(StringComparer.Ordinal);

    internal PortableSourceMediumEnvironment(IReadOnlyList<PortableTypedProcessMedium> media)
    {
        int slot = 0;
        foreach (var medium in media)
        {
            if (!namespaces.Add(medium.Name))
                throw new InvalidDataException("Duplicate medium namespace.");
            foreach (var resource in medium.Resources)
            {
                var type = new PortableEntityTypeEntry(resource.Primitive, TypeModifiers.None, 0)
                    .Designate(new EntityDomain.CommonMedium(EntityDomain.SourceBinder(medium.Name)));
                if (!individuals.TryAdd((medium.Name, resource.Name), new(slot++, type)))
                    throw new InvalidDataException("Duplicate shared individual declaration.");
            }
        }
    }

    internal void AddAggregate(string medium, string name, int slot, PortableAggregateContract contract)
    {
        namespaces.Add(medium);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint))
            .Designate(new EntityDomain.CommonMedium(EntityDomain.SourceBinder(medium)));
        if (!individuals.TryAdd((medium, name), new(slot, type, contract)))
            throw new InvalidDataException("Duplicate shared individual declaration.");
    }

    internal IEnumerable<PortableAggregateContract> AggregateContracts => individuals.Values.Where(i => i.Contract is not null).Select(i => i.Contract!).DistinctBy(c => c.Fingerprint);

    internal bool Contains(string name) => namespaces.Contains(name);
    internal Individual Resolve(string medium, string name) =>
        individuals.TryGetValue((medium, name), out var item) ? item :
        throw new SyntaxException(0xBAD08C, $"Unknown individual '{medium}.{name}'.");
}
