using System.Collections.ObjectModel;
using System.Text;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Bind independently selected, normalized source declarations to
/// logical aggregate contracts. Module author is not an authenticated origin.
/// The caller supplies authority; binary claims never populate this catalog.</summary>
internal sealed class PortableSourceNominalContracts
{
    internal NominalTypeCatalog Catalog { get; }
    internal IReadOnlyDictionary<Guid, PortableAggregateContract> ByDeclaration { get; }
    internal IReadOnlyDictionary<string, PortableAggregateContract> Trusted { get; }
    internal IReadOnlyDictionary<Guid, IReadOnlyList<UType>> ConstructorFields { get; }
    internal IReadOnlyDictionary<Guid, Ubytec.Language.HighLevel.Func> Constructors { get; }

    private PortableSourceNominalContracts(NominalTypeCatalog catalog,
        Dictionary<Guid, PortableAggregateContract> contracts,
        Dictionary<Guid, IReadOnlyList<UType>> fields,
        Dictionary<Guid, Ubytec.Language.HighLevel.Func> constructors)
    {
        Catalog = catalog;
        Constructors = new ReadOnlyDictionary<Guid, Ubytec.Language.HighLevel.Func>(constructors);
        ConstructorFields = new ReadOnlyDictionary<Guid, IReadOnlyList<UType>>(fields);
        ByDeclaration = new ReadOnlyDictionary<Guid, PortableAggregateContract>(contracts);
        Trusted = new ReadOnlyDictionary<string, PortableAggregateContract>(
            contracts.Values.ToDictionary(c => c.Fingerprint, StringComparer.Ordinal));
    }

    internal PortableAggregateContract Resolve(UType type)
    {
        if (type.Type != PrimitiveType.CustomType || type.ID is not Guid id ||
            type.Modifiers != TypeModifiers.None || type.FixedArraySize != 1 ||
            !ByDeclaration.TryGetValue(id, out var contract))
            throw new InvalidDataException("Type does not identify an admitted inline nominal declaration.");
        return contract;
    }

    internal static PortableSourceNominalContracts Bind(Module module, string authority)
    {
        if (string.IsNullOrWhiteSpace(authority)) throw new InvalidDataException("Nominal origin must be selected independently.");
        ConfidentialityGuard.RequireClearModule(module);
        if (module.Structs.Length > PortableAggregateContractTable.MaxContracts)
            throw new InvalidDataException("Nominal declaration count limit.");

        // This profile deliberately admits only plain inline struct fields.
        // Properties, methods, class identity and access restrictions require
        // their own semantic admission, not a guessed storage representation.
        var declarations = new Dictionary<Guid, Struct>();
        var constructors = new Dictionary<Guid, Ubytec.Language.HighLevel.Func>();
        var claims = new Dictionary<Guid, NominalTypeUse>();
        var descriptions = new List<NominalTypeDeclaration>();
        foreach (var declaration in module.Structs)
        {
            if (declaration.Modifiers != TypeModifiers.None ||
                declaration.Fields.Length is < 1 or > PortableAggregateContract.MaxLeaves ||
                declaration.Properties.Length != 0 || declaration.Functions.Length > 1 ||
                declaration.Actions.Length != 0 || declaration.Locals is not null || declaration.Globals is not null ||
                !declarations.TryAdd(declaration.ID, declaration))
                throw new InvalidDataException("Unsupported or duplicate inline struct declaration.");
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
            writer.Write("UBYTEC-SOURCE-INLINE-STRUCT-V0");
            writer.Write(declaration.Name);
            writer.Write(declaration.Fields.Length);
            foreach (var field in declaration.Fields)
            {
                var type = field.Type;
                if (field.Modifiers != TypeModifiers.None || field.Value is not null ||
                    type.DesignationDepth != 0 ||
                    (type.Modifiers & ~TypeModifiers.IsArray) != 0 ||
                    type.FixedArraySize is < 1 or > PortableAggregateContract.MaxLeaves ||
                    !type.IsArray && type.FixedArraySize != 1)
                    throw new InvalidDataException("Unsupported inline field access, initializer or storage shape.");
                writer.Write(field.Name);
                writer.Write((byte)type.Type);
                writer.Write((uint)type.Modifiers);
                writer.Write(type.FixedArraySize);
                writer.Write(type.ID.HasValue);
                if (type.ID is Guid id) writer.Write(id.ToByteArray(bigEndian: true));
            }
            if (declaration.Functions.Length == 1)
            {
                var constructor = declaration.Functions[0];
                var result = constructor.ReturnType;
                if (constructor.Name != "init" || constructor.Modifiers != TypeModifiers.None ||
                    constructor.Definition is null || constructor.Locals is not null ||
                    result.Type != PrimitiveType.CustomType || result.ID != declaration.ID ||
                    result.Modifiers != TypeModifiers.None || result.DesignationDepth != 0 || result.FixedArraySize != 1 ||
                    constructor.Arguments.Any(a => a.Modifiers != TypeModifiers.None || a.Type.DesignationDepth != 0 ||
                        (a.Type.Modifiers & ~TypeModifiers.IsArray) != 0))
                    throw new InvalidDataException("Constructor must be a clear init function with ordinary arguments and its exact nominal result.");
                constructors.Add(declaration.ID, constructor);
                // Constructor signature is part of the type's definition
                // contract; the executable body is admitted as code.
                writer.Write("UBYTEC-NOMINAL-CONSTRUCTOR-V0");
                writer.Write(constructor.Arguments.Length);
                foreach (var argument in constructor.Arguments)
                {
                    var type = argument.Type;
                    writer.Write(argument.Name);
                    writer.Write((byte)type.Type);
                    writer.Write((uint)type.Modifiers);
                    writer.Write(type.FixedArraySize);
                    writer.Write(type.ID.HasValue);
                    if (type.ID is Guid id) writer.Write(id.ToByteArray(bigEndian: true));
                }
            }
            writer.Flush();
            descriptions.Add(NominalTypeDeclaration.FromNormalized(authority, module.Name, module.Version,
                declaration, stream.ToArray()));
        }
        var catalog = new NominalTypeCatalog(descriptions);
        foreach (var declaration in descriptions)
        {
            var id = declaration.Identity.DeclarationId;
            claims.Add(id, catalog.Bind(new(PrimitiveType.CustomType, id: id, name: declaration.DisplayName),
                declaration.Identity, declaration.DefinitionDigest));
        }

        var layouts = new Dictionary<Guid, StaticStorageLayout>();
        var active = new HashSet<Guid>();
        int budget = PortableAggregateContract.MaxNodes * 4;
        StaticStorageLayout Build(UType type, int depth)
        {
            if (depth > PortableAggregateContract.MaxDepth || --budget < 0)
                throw new InvalidDataException("Nominal layout complexity limit.");
            var scalar = new UType(type.Type, id: type.ID, name: type.Name);
            StaticStorageLayout layout;
            if (type.Type == PrimitiveType.CustomType)
            {
                if (type.ID is not Guid id || !declarations.TryGetValue(id, out var declaration))
                    throw new InvalidDataException("Unknown inline nominal field identity.");
                if (!layouts.TryGetValue(id, out var existing))
                {
                    if (!active.Add(id)) throw new InvalidDataException("Recursive inline storage has no finite layout.");
                    var fields = declaration.Fields.Select(f => (f.Name, Build(f.Type, depth + 1))).ToArray();
                    layout = StaticStorageLayout.Aggregate(scalar, fields);
                    active.Remove(id);
                    layouts.Add(id, layout);
                }
                else layout = existing;
            }
            else
            {
                if (!PortableCallableTable.IsScalarSignatureType(type.Type, 0, 1, false))
                    throw new InvalidDataException("Unsupported inline scalar field.");
                layout = StaticStorageLayout.Scalar(scalar, 1);
            }
            return type.IsArray ? StaticStorageLayout.ArrayOf(layout, type.FixedArraySize) : layout;
        }

        var contracts = new Dictionary<Guid, PortableAggregateContract>();
        long totalBytes = 4;
        foreach (var declaration in declarations.Values)
        {
            var layout = Build(new(PrimitiveType.CustomType, id: declaration.ID, name: declaration.Name), 0);
            var contract = PortableAggregateContract.Bind(layout, catalog, claims);
            totalBytes += 36L + contract.EncodeDescriptor().Length;
            if (totalBytes > PortableAggregateContractTable.MaxBytes)
                throw new InvalidDataException("Source nominal descriptor table byte limit.");
            contracts.Add(declaration.ID, contract);
        }
        return new(catalog, contracts, declarations.ToDictionary(p => p.Key,
            p => (IReadOnlyList<UType>)Array.AsReadOnly(p.Value.Fields.Select(f => f.Type).ToArray())), constructors);
    }
}
