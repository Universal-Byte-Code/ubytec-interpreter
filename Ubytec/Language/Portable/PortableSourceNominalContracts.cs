using System.Collections.ObjectModel;
using System.Text;
using Ubytec.Language.HighLevel;
using Ubytec.Language.HighLevel.Interfaces;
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
    internal IReadOnlyDictionary<(Guid Owner, string Name), Ubytec.Language.HighLevel.Func> Methods { get; }
    internal IReadOnlyDictionary<(NominalTypeIdentity Owner, string Member), TypeModifiers> FieldVisibility { get; }

    private PortableSourceNominalContracts(NominalTypeCatalog catalog,
        Dictionary<Guid, PortableAggregateContract> contracts,
        Dictionary<Guid, IReadOnlyList<UType>> fields,
        Dictionary<Guid, Ubytec.Language.HighLevel.Func> constructors,
        Dictionary<(Guid Owner, string Name), Ubytec.Language.HighLevel.Func> methods,
        Dictionary<(NominalTypeIdentity Owner, string Member), TypeModifiers> fieldVisibility)
    {
        Catalog = catalog;
        FieldVisibility = new ReadOnlyDictionary<(NominalTypeIdentity Owner, string Member), TypeModifiers>(fieldVisibility);
        Methods = new ReadOnlyDictionary<(Guid Owner, string Name), Ubytec.Language.HighLevel.Func>(methods);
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

    private sealed record InlineMember(string Name, UType Type, TypeModifiers Modifiers);
    private sealed record InlineDeclaration(IUbytecContextEntity Entity, InlineMember[] Fields,
        Ubytec.Language.HighLevel.Func[] Functions, string DefinitionTag);

    internal static PortableSourceNominalContracts Bind(Module module, string authority, bool admitRestricted = false)
    {
        if (string.IsNullOrWhiteSpace(authority)) throw new InvalidDataException("Nominal origin must be selected independently.");
        ConfidentialityGuard.RequireClearModule(module);
        bool AdmittedMember(TypeModifiers modifiers) => PortableNominalVisibility.AdmittedClosedMember(modifiers) ||
            admitRestricted && PortableNominalVisibility.RequiresOwnedAdmission(modifiers);
        if ((long)module.Structs.Length + module.Records.Length + module.Classes.Length > PortableAggregateContractTable.MaxContracts)
            throw new InvalidDataException("Nominal declaration count limit.");

        // Struct fields and accessor-free record properties are ordinary
        // inline storage. Explicit accessors must not be bypassed by
        // treating their properties as raw fields.
        var declarations = new Dictionary<Guid, InlineDeclaration>();
        var constructors = new Dictionary<Guid, Ubytec.Language.HighLevel.Func>();
        var methods = new Dictionary<(Guid Owner, string Name), Ubytec.Language.HighLevel.Func>();
        var claims = new Dictionary<Guid, NominalTypeUse>();
        var descriptions = new List<NominalTypeDeclaration>();
        var candidates = new List<InlineDeclaration>();
        foreach (var declaration in module.Structs)
        {
            if (declaration.Properties.Length != 0 || declaration.Actions.Length != 0 ||
                declaration.Locals is not null || declaration.Globals is not null ||
                declaration.Fields.Any(f => f.Value is not null))
                throw new InvalidDataException("Unsupported inline struct members.");
            candidates.Add(new(declaration,
                declaration.Fields.Select(f => new InlineMember(f.Name, f.Type, f.Modifiers)).ToArray(),
                declaration.Functions, "UBYTEC-SOURCE-INLINE-STRUCT-V0"));
        }
        foreach (var declaration in module.Records)
        {
            if (declaration.Actions.Length != 0 || declaration.Locals is not null ||
                declaration.Globals is not null || declaration.Properties.Any(p => p.AccessorContext.ToArray().Length != 0))
                throw new InvalidDataException("Only accessor-free inline record properties are admitted.");
            candidates.Add(new(declaration,
                declaration.Properties.Select(p => new InlineMember(p.Name, p.Type, p.Modifiers)).ToArray(),
                declaration.Functions, "UBYTEC-SOURCE-INLINE-RECORD-V0"));
        }
        foreach (var declaration in module.Classes)
        {
            // Inline class content is a representation, not an implicit
            // heap reference. Binding and designation establish identity
            // and lifetime just as for every other contextual individual.
            if (declaration.Properties.Length != 0 || declaration.Actions.Length != 0 ||
                declaration.Locals is not null || declaration.Globals is not null ||
                declaration.Interfaces.Length != 0 || declaration.Classes.Length != 0 ||
                declaration.Structs.Length != 0 || declaration.Records.Length != 0 ||
                declaration.Enums.Length != 0 || declaration.Fields.Any(f => f.Value is not null))
                throw new InvalidDataException("Unsupported inline class members or nested declarations.");
            candidates.Add(new(declaration,
                declaration.Fields.Select(f => new InlineMember(f.Name, f.Type, f.Modifiers)).ToArray(),
                declaration.Functions, "UBYTEC-SOURCE-INLINE-CLASS-V0"));
        }
        foreach (var candidate in candidates)
        {
            var declaration = candidate.Entity;
            if (declaration.Modifiers != TypeModifiers.None ||
                candidate.Fields.Length is < 1 or > PortableAggregateContract.MaxLeaves ||
                candidate.Functions.Length > 4096 || !declarations.TryAdd(declaration.ID, candidate))
                throw new InvalidDataException("Unsupported or duplicate inline nominal declaration.");
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
            writer.Write(candidate.DefinitionTag);
            writer.Write(declaration.Name);
            writer.Write(candidate.Fields.Length);
            foreach (var field in candidate.Fields)
            {
                var type = field.Type;
                if (!AdmittedMember(field.Modifiers) ||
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
            foreach (var constructor in candidate.Functions.Where(f => f.Name == "init"))
            {
                var result = constructor.ReturnType;
                if (constructor.Name != "init" || !AdmittedMember(constructor.Modifiers) ||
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
            var instanceMethods = candidate.Functions.Where(f => f.Name != "init")
                .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
            if (instanceMethods.Length != 0)
            {
                writer.Write("UBYTEC-NOMINAL-METHODS-V0");
                writer.Write(instanceMethods.Length);
                foreach (var sourceMethod in instanceMethods)
                {
                    if (!AdmittedMember(sourceMethod.Modifiers) || sourceMethod.Definition is null || sourceMethod.Locals is not null ||
                        sourceMethod.Arguments.Any(a => a.Name is "this" or "$this"))
                        throw new InvalidDataException("Invalid nominal method or reserved receiver binding.");
                    // Source methods have an implicit receiver. Preserve the
                    // explicit argument-zero ABI without treating a user
                    // argument of the owning type as that receiver.
                    var receiver = new Argument("$this",
                        new UType(PrimitiveType.CustomType, id: declaration.ID, name: declaration.Name, designationDepth: 1),
                        new Guid(System.Security.Cryptography.SHA256.HashData(sourceMethod.ID.ToByteArray()).AsSpan(0, 16)));
                    var method = new Func(sourceMethod.Name, sourceMethod.ReturnType, sourceMethod.ID,
                        [receiver, .. sourceMethod.Arguments], sourceMethod.Locals, sourceMethod.Modifiers, sourceMethod.Definition);
                    if (!methods.TryAdd((declaration.ID, method.Name), method))
                        throw new InvalidDataException("Duplicate nominal method.");
                    writer.Write(method.Name);
                    void WriteType(UType type)
                    {
                        writer.Write((byte)type.Type);
                        writer.Write((uint)type.Modifiers);
                        writer.Write(type.FixedArraySize);
                        writer.Write(type.DesignationDepth);
                        writer.Write(type.ID.HasValue);
                        if (type.ID is Guid id) writer.Write(id.ToByteArray(bigEndian: true));
                        for (var layer = type.DesignationDomains; layer is not null; layer = layer.Inner)
                            if (layer.Binder is not null)
                                throw new InvalidDataException("Common-medium method signatures are not admitted.");
                    }
                    WriteType(method.ReturnType);
                    writer.Write(method.Arguments.Length);
                    foreach (var argument in method.Arguments)
                    {
                        writer.Write(argument.Name);
                        writer.Write((uint)argument.Modifiers);
                        WriteType(argument.Type);
                    }
                }
            }
            // Preserve the digest of previous declarations with no explicit
            // visibility, while pinning all explicit visibility declarations.
            var visibleMembers = candidate.Fields.Select(f => (Kind: 0, f.Name, f.Modifiers))
                .Concat(candidate.Functions.Select(f => (Kind: 1, f.Name, f.Modifiers)))
                .Where(m => m.Modifiers != TypeModifiers.None)
                .OrderBy(m => m.Kind).ThenBy(m => m.Name, StringComparer.Ordinal).ToArray();
            if (visibleMembers.Length != 0)
            {
                writer.Write("UBYTEC-NOMINAL-MEMBER-VISIBILITY-V0");
                writer.Write(visibleMembers.Length);
                foreach (var member in visibleMembers)
                {
                    writer.Write(member.Kind);
                    writer.Write(member.Name);
                    writer.Write((uint)member.Modifiers);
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

        var restricted = declarations.Where(p => p.Value.Fields.Any(f =>
            PortableNominalVisibility.RequiresOwnedAdmission(f.Modifiers)) ||
            p.Value.Functions.Any(f => PortableNominalVisibility.RequiresOwnedAdmission(f.Modifiers)))
            .Select(p => p.Key).ToHashSet();
        var contracts = new Dictionary<Guid, PortableAggregateContract>();
        long totalBytes = 4;
        foreach (var candidate in declarations.Values)
        {
            var declaration = candidate.Entity;
            var layout = Build(new(PrimitiveType.CustomType, id: declaration.ID, name: declaration.Name), 0);
            var contract = PortableAggregateContract.Bind(layout, catalog, claims, restricted);
            totalBytes += 36L + contract.EncodeDescriptor().Length;
            if (totalBytes > PortableAggregateContractTable.MaxBytes)
                throw new InvalidDataException("Source nominal descriptor table byte limit.");
            contracts.Add(declaration.ID, contract);
        }
        return new(catalog, contracts, declarations.ToDictionary(p => p.Key,
            p => (IReadOnlyList<UType>)Array.AsReadOnly(p.Value.Fields.Select(f => f.Type).ToArray())), constructors, methods,
            descriptions.SelectMany(d => declarations[d.Identity.DeclarationId].Fields.Select(f =>
                (Key: (d.Identity, f.Name), Value: f.Modifiers))).ToDictionary(p => p.Key, p => p.Value));
    }
}
