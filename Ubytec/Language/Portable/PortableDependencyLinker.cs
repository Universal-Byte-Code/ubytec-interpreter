namespace Ubytec.Language.Portable;

/// <summary>Resolution status is not a runtime grant or a callable capability.</summary>
public enum PortableImportResolutionKind
{
    /// <summary>Import remains externally mediated.</summary>
    External,
    /// <summary>Import matched an explicitly linked provider.</summary>
    LinkedProvider,
    /// <summary>Import targets the reserved supervisor namespace.</summary>
    Supervisor
}

/// <summary>Identity of an import slot before and after linking.</summary>
[CLSCompliant(false)]
public sealed record PortableImportSite(string Module, string SourceDigest,
    uint OriginalImportIndex, uint LinkedImportIndex);

/// <summary>Exact provider identity selected from the linked library set.</summary>
[CLSCompliant(false)]
public sealed record PortableProviderSite(string Module, string SourceDigest,
    string Symbol, uint LinkedExportIndex, uint LinkedFunctionIndex);

/// <summary>A resolved dependency; a matching export never implies permission to call.</summary>
[CLSCompliant(false)]
public sealed record PortableImportResolution(PortableImportSite Import, string RequestedModule,
    string RequestedSymbol, PortableImportResolutionKind Kind, PortableProviderSite? Provider);

/// <summary>Combined projection and dependency plan. Neither is executable admission.</summary>
[CLSCompliant(false)]
public sealed record PortableDependencyLinkResult(PortableModuleLinkResult Link,
    IReadOnlyList<PortableImportResolution> Imports);

/// <summary>Resolve mediated dependencies without rewriting CALL instructions or granting authority.</summary>
[CLSCompliant(false)]
public static class PortableDependencyLinker
{
    /// <summary>Reserved namespace for supervisor-mediated imports.</summary>
    public const string SupervisorModule = "ubytec.runtime";

    /// <summary>Resolve only against explicitly supplied, verified libraries. Missing modules may
    /// remain external; a present module with a missing or incompatible export is a link error.</summary>
    public static PortableDependencyLinkResult Link(IEnumerable<PortableLinkInput> modules,
        bool requireAllLibraryImports = false)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var inputs = modules.ToArray();
        if (inputs.Any(x => string.Equals(x.Module, SupervisorModule, StringComparison.Ordinal)))
            throw new InvalidDataException("The supervisor namespace cannot be supplied as a library.");
        var linked = PortableModuleLinker.Link(inputs);
        var code = linked.Executable;
        var owners = linked.Maps.ToDictionary(x => x.Module, StringComparer.Ordinal);
        var exports = code.Exports.Select((export, index) =>
                (Name: code.Strings[(int)export.SymbolStringIndex], Index: (uint)index, Export: export))
            .ToDictionary(x => x.Name, StringComparer.Ordinal);
        var resolutions = new List<PortableImportResolution>();

        foreach (var map in linked.Maps)
        {
            for (int old = 0; old < map.Imports.Count; old++)
            {
                uint index = map.Imports[old];
                var import = code.Imports[(int)index];
                string module = code.Strings[(int)import.ModuleStringIndex];
                string symbol = code.Strings[(int)import.SymbolStringIndex];
                var site = new PortableImportSite(map.Module, map.SourceDigest, (uint)old, index);
                if (string.Equals(module, SupervisorModule, StringComparison.Ordinal))
                {
                    resolutions.Add(new(site, module, symbol, PortableImportResolutionKind.Supervisor, null));
                    continue;
                }
                if (!owners.TryGetValue(module, out var provider))
                {
                    if (requireAllLibraryImports)
                        throw new InvalidDataException($"Missing provider module '{module}' for {map.Module} import {old}.");
                    resolutions.Add(new(site, module, symbol, PortableImportResolutionKind.External, null));
                    continue;
                }
                if (symbol.Contains("::", StringComparison.Ordinal) ||
                    !exports.TryGetValue(module + "::" + symbol, out var found) ||
                    !provider.Functions.Contains(found.Export.FunctionIndex))
                    throw new InvalidDataException($"Provider '{module}' does not export '{symbol}'.");
                if (import.ReturnTypeIndex != found.Export.ReturnTypeIndex ||
                    !import.Arguments.SequenceEqual(found.Export.Arguments))
                    throw new InvalidDataException($"Boundary signature mismatch for '{module}::{symbol}'.");
                resolutions.Add(new(site, module, symbol, PortableImportResolutionKind.LinkedProvider,
                    new(module, provider.SourceDigest, symbol, found.Index, found.Export.FunctionIndex)));
            }
        }
        return new(linked, Array.AsReadOnly(resolutions.OrderBy(x => x.Import.LinkedImportIndex).ToArray()));
    }
}
