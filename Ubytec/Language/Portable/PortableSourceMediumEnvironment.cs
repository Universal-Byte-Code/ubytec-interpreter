using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Static namespace of declared individuals, independent of
/// per-process resolution grants and dynamic identities. A source
/// expression selects a declaration; topology and runtime admit access.</summary>
internal sealed class PortableSourceMediumEnvironment
{
    internal sealed record Individual(int Slot, PortableEntityTypeEntry Type);
    private readonly Dictionary<string, Individual> individuals = new(StringComparer.Ordinal);
    internal string Name { get; }

    internal PortableSourceMediumEnvironment(PortableTypedProcessMedium medium)
    {
        Name = medium.Name;
        var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0)
            .Designate(new EntityDomain.CommonMedium(EntityDomain.SourceBinder(Name)));
        for (int i = 0; i < medium.Resources.Count; i++)
            if (!individuals.TryAdd(medium.Resources[i].Name, new(i, type)))
                throw new InvalidDataException("Duplicate shared individual declaration.");
    }

    internal Individual Resolve(string name) => individuals.TryGetValue(name, out var item) ? item :
        throw new SyntaxException(0xBAD08C, $"Unknown individual '{Name}.{name}'.");
}
