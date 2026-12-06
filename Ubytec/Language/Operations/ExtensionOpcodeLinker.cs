using Ubytec.Language.Syntax.Scopes;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ubytec.Language.Operations.Extended;

namespace Ubytec.Language.Operations;

/// <summary>Semantic package identity, independent of effective wire addresses.</summary>
public sealed record ExtensionPackageKey(string Authority, string Namespace, string Version);

/// <summary>Manifest identity retained independently of its effective allocation.</summary>
public sealed record LinkedExtensionPackage(ExtensionPackageKey Key, bool Canonical, string ManifestDigest);

/// <summary>A single linked instruction in an immutable symbolic link context.</summary>
public sealed record LinkedExtensionOpcode(ExtensionPackageKey Package, string Mnemonic,
    OpcodeId Local, OpcodeId Effective);

/// <summary>Symbolic link result. Does not admit executable code or grant authority.</summary>
public sealed class ExtensionOpcodeLink
{
    private readonly Dictionary<OpcodeId, LinkedExtensionOpcode> effective;
    private readonly Dictionary<(ExtensionPackageKey, OpcodeId), LinkedExtensionOpcode> local;
    private readonly Dictionary<string, Dictionary<string, LinkedExtensionOpcode>> symbols =
        new(StringComparer.Ordinal);

    internal ExtensionOpcodeLink(List<LinkedExtensionOpcode> entries, string registryAuthority,
        int registryVersion, string registryDigest, LinkedExtensionPackage[] packages)
    {
        RegistryAuthority = registryAuthority;
        RegistryVersion = registryVersion;
        RegistryDigest = registryDigest;
        Packages = Array.AsReadOnly(packages);
        Entries = entries.AsReadOnly();
        effective = entries.ToDictionary(x => x.Effective);
        local = entries.ToDictionary(x => (x.Package, x.Local));
        foreach (var entry in entries)
        {
            if (!symbols.TryGetValue(entry.Package.Namespace, out var names))
                symbols.Add(entry.Package.Namespace, names = new(StringComparer.OrdinalIgnoreCase));
            names.Add(entry.Mnemonic, entry);
        }
    }

    /// <summary>Authority of the trusted extension registry.</summary>
    public string RegistryAuthority { get; }
    /// <summary>Version of the registry schema.</summary>
    public int RegistryVersion { get; }
    /// <summary>Digest identifying the trusted registry input.</summary>
    public string RegistryDigest { get; }
    /// <summary>Linked packages with their manifest identities.</summary>
    public IReadOnlyList<LinkedExtensionPackage> Packages { get; }
    /// <summary>Linked opcode identities and their effective addresses.</summary>
    public IReadOnlyList<LinkedExtensionOpcode> Entries { get; }

    /// <summary>Resolve a qualified symbolic opcode name.</summary>
    public LinkedExtensionOpcode Resolve(string opcodeNamespace, string mnemonic) =>
        LexicalLookup.TryResolveQualified(symbols, opcodeNamespace, mnemonic, out var entry)
            ? entry : throw new KeyNotFoundException($"Unknown extension symbol '{opcodeNamespace}::{mnemonic}'.");

    /// <summary>Resolve a package-local opcode identifier.</summary>
    public LinkedExtensionOpcode ResolveLocal(ExtensionPackageKey package, OpcodeId id) => local[(package, id)];

    /// <summary>Resolve an allocated effective opcode identifier.</summary>
    public LinkedExtensionOpcode ResolveEffective(OpcodeId id) => effective[id];

    /// <summary>Resolve a mnemonic within the supplied visible namespaces.</summary>
    public LinkedExtensionOpcode ResolveVisible(string mnemonic, IEnumerable<string> visibleNamespaces)
    {
        return LexicalLookup.ResolveUnique(symbols, visibleNamespaces, mnemonic, out var entry) switch
        {
            SymbolResolutionStatus.Found => entry,
            SymbolResolutionStatus.Ambiguous => throw new InvalidOperationException($"Ambiguous extension mnemonic '{mnemonic}'."),
            _ => throw new KeyNotFoundException($"Unknown visible extension mnemonic '{mnemonic}'.")
        };
    }
}

/// <summary>Deterministic v0 linker for package-local recursive opcode namespaces.</summary>
public static class ExtensionOpcodeLinker
{
    private sealed record Group(int Depth, byte Code, (string Mnemonic, byte Code)[] Operations);
    private sealed record Package(ExtensionPackageKey Key, bool Canonical, Group[] Groups, string ManifestDigest);

    /// <summary>Link manifests against a host-selected trusted registry snapshot.
    /// The caller is responsible for authenticating that registry and package contents.</summary>
    public static ExtensionOpcodeLink Link(string trustedRegistryJson, IEnumerable<string> manifests)
    {
        using var registry = JsonDocument.Parse(trustedRegistryJson);
        RejectDuplicates(registry.RootElement);
        var root = registry.RootElement;
        string authority = ReadString(root, "authority");
        int version = root.GetProperty("registryVersion").GetInt32();
        if (version <= 0) throw new FormatException("Invalid registry version.");
        var registryGroups = root.GetProperty("extensionGroups");
        var occupied = new HashSet<(int Depth, byte Group)>();
        foreach (var property in registryGroups.EnumerateObject())
        {
            var key = property.Name.Split(':');
            if (key.Length != 2 || !int.TryParse(key[0], NumberStyles.None, CultureInfo.InvariantCulture, out int depth) ||
                depth < 1 || !key[1].StartsWith("0x", StringComparison.Ordinal) ||
                !byte.TryParse(key[1].AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte group) ||
                group == 255 || property.Name != GroupKey(depth, group) || !occupied.Add((depth, group)))
                throw new FormatException($"Invalid registry group '{property.Name}'.");
        }

        var packages = manifests.Select(json => Parse(json, authority, version))
            .OrderBy(x => x.Key.Authority, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Namespace, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Version, StringComparer.Ordinal).ToArray();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var canonicalGroups = new HashSet<(int, byte)>();
        foreach (var package in packages)
        {
            if (!namespaces.Add(package.Key.Namespace))
                throw new InvalidOperationException($"Duplicate package namespace '{package.Key.Namespace}'.");
            if (!package.Canonical) continue;
            foreach (var group in package.Groups)
            {
                if (group.Depth > ExtendedOpcodeFactory.MAX_SUPPORTED_ESCAPE_DEPTH)
                    throw new NotSupportedException("Canonical group exceeds supported depth.");
                if (!canonicalGroups.Add((group.Depth, group.Code)))
                    throw new InvalidOperationException("Canonical group collision.");
                ValidateCanonical(registryGroups, package, group);
            }
        }

        var entries = new List<LinkedExtensionOpcode>();
        int next = 0;
        foreach (var package in packages)
            foreach (var group in package.Groups)
            {
                int depth = group.Depth;
                byte code = group.Code;
                if (!package.Canonical)
                {
                    do
                    {
                        if (next >= ExtendedOpcodeFactory.MAX_SUPPORTED_ESCAPE_DEPTH * 15)
                            throw new NotSupportedException("Effective extension group space exhausted for this implementation.");
                        depth = next / 15 + 1;
                        code = (byte)(0xF0 + next % 15);
                        next++;
                    } while (!occupied.Add((depth, code)));
                }
                foreach (var operation in group.Operations)
                    entries.Add(new(package.Key, operation.Mnemonic,
                        new OpcodeId(group.Depth, group.Code, operation.Code),
                        new OpcodeId(depth, code, operation.Code)));
            }
        return new ExtensionOpcodeLink(entries, authority, version, Digest(trustedRegistryJson),
            packages.Select(p => new LinkedExtensionPackage(p.Key, p.Canonical, p.ManifestDigest)).ToArray());
    }

    private static Package Parse(string json, string registryAuthority, int registryVersion)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        RejectDuplicates(root);
        Shape(root, "registryAuthority", "registryVersion", "authority", "namespace", "version", "binding", "groups");
        if (ReadString(root, "registryAuthority") != registryAuthority ||
            root.GetProperty("registryVersion").GetInt32() != registryVersion)
            throw new InvalidOperationException("Manifest targets another ISA registry.");
        var key = new ExtensionPackageKey(ReadString(root, "authority"), ReadString(root, "namespace"), ReadString(root, "version"));
        if (key.Namespace == "core" ||
            !Regex.IsMatch(key.Namespace, @"\A[A-Za-z_][A-Za-z0-9_-]*(\.[A-Za-z_][A-Za-z0-9_-]*)*\z") ||
            !Regex.IsMatch(key.Version, @"\A[A-Za-z0-9][A-Za-z0-9.+-]*\z"))
            throw new FormatException("Invalid extension namespace or version.");
        bool canonical = ReadString(root, "binding") switch
        {
            "canonical" => true,
            "relocatable" => false,
            _ => throw new FormatException("Unknown extension binding.")
        };
        var groups = new List<Group>();
        var groupIds = new HashSet<(int, byte)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in root.GetProperty("groups").EnumerateArray())
        {
            Shape(item, "escapeDepth", "group", "opcodes");
            int depth = item.GetProperty("escapeDepth").GetInt32();
            byte group = ReadByte(item, "group");
            if (depth < 1 || !groupIds.Add((depth, group)))
                throw new FormatException("Invalid or duplicate local group.");
            var operations = new List<(string Mnemonic, byte Code)>();
            var opcodes = new HashSet<byte>();
            foreach (var op in item.GetProperty("opcodes").EnumerateArray())
            {
                Shape(op, "mnemonic", "opcode");
                string mnemonic = ReadString(op, "mnemonic");
                byte code = ReadByte(op, "opcode");
                if (!Regex.IsMatch(mnemonic, @"\A[A-Za-z0-9_]+\z") || !names.Add(mnemonic) || !opcodes.Add(code))
                    throw new FormatException("Invalid or duplicate local opcode or mnemonic.");
                operations.Add((mnemonic, code));
            }
            if (operations.Count == 0) throw new FormatException("Empty extension group.");
            groups.Add(new(depth, group, operations.OrderBy(x => x.Code).ToArray()));
        }
        if (groups.Count == 0) throw new FormatException("Empty extension package.");
        return new(key, canonical, groups.OrderBy(x => x.Depth).ThenBy(x => x.Code).ToArray(), Digest(json));
    }

    private static string Digest(string json) =>
        Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(json)));

    private static void ValidateCanonical(JsonElement registry, Package package, Group group)
    {
        if (!registry.TryGetProperty(GroupKey(group.Depth, group.Code), out var allocation) ||
            ReadString(allocation, "status") != "assigned" ||
            ReadString(allocation, "authority") != package.Key.Authority ||
            ReadString(allocation, "package") != package.Key.Namespace ||
            ReadString(allocation, "packageVersion") != package.Key.Version)
            throw new InvalidOperationException("Canonical extension group is not assigned to this package.");
        foreach (var operation in group.Operations)
        {
            if (!allocation.GetProperty("opcodes").TryGetProperty($"0x{operation.Code:X2}", out var op) ||
                ReadString(op, "status") != "assigned" ||
                !string.Equals(ReadString(op, "name"), operation.Mnemonic, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Canonical opcode does not match its registry allocation.");
        }
    }

    private static string GroupKey(int depth, byte group) =>
        depth.ToString(CultureInfo.InvariantCulture) + $":0x{group:X2}";

    private static byte ReadByte(JsonElement item, string name)
    {
        int value = item.GetProperty(name).GetInt32();
        return value is >= 0 and <= 254 ? (byte)value : throw new FormatException("Invalid opcode byte.");
    }

    private static string ReadString(JsonElement item, string name)
    {
        string? value = item.TryGetProperty(name, out var property) ? property.GetString() : null;
        return !string.IsNullOrWhiteSpace(value) ? value : throw new FormatException($"Missing '{name}'.");
    }

    private static void Shape(JsonElement item, params string[] keys)
    {
        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != keys.Length ||
            keys.Any(key => !item.TryGetProperty(key, out _)))
            throw new FormatException("Unexpected or missing manifest properties.");
    }

    private static void RejectDuplicates(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new FormatException($"Duplicate JSON property '{property.Name}'.");
                RejectDuplicates(property.Value);
            }
        }
        else if (item.ValueKind == JsonValueKind.Array)
            foreach (var element in item.EnumerateArray()) RejectDuplicates(element);
    }

    internal static ExtensionOpcodeLink BuiltInLink() =>
        Link(ReadResource("Ubytec.ISA.opcodes.json"), [ReadResource("Ubytec.ISA.extended-stack.json")]);

    // Separate host-selected link context: the experimental typed package
    // is not admitted into the existing scalar source factory.
    internal static ExtensionOpcodeLink TypedDesignationLink() =>
        Link(ReadResource("Ubytec.ISA.opcodes.json"), [ReadResource("Ubytec.ISA.typed-designation.json"), ReadResource("Ubytec.ISA.typed-temporal.json")]);

    internal static ExtensionOpcodeLink TypedAuthorityLink() =>
        Link(ReadResource("Ubytec.ISA.opcodes.json"), [ReadResource("Ubytec.ISA.typed-designation-authority.json"), ReadResource("Ubytec.ISA.typed-temporal.json")]);

    internal static ExtensionOpcodeLink TypedAuthorityQueryLink() =>
        Link(ReadResource("Ubytec.ISA.opcodes.json"), [ReadResource("Ubytec.ISA.typed-designation-query.json"), ReadResource("Ubytec.ISA.typed-temporal.json")]);

    private static string ReadResource(string name)
    {
            using var stream = typeof(ExtensionOpcodeLinker).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Missing embedded ISA resource '{name}'.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
    }
}
