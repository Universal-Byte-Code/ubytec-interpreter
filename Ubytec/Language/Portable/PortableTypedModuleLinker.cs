using System.Security.Cryptography;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

// Host-selected contracts over semantic operands, not UInt64 loan carriers.
// An import occupies a local, trap-only signature stub; only an explicit
// binding may replace calls to that stub during static closed-world linking.
internal sealed record PortableTypedImport(int Stub, string Module, string Symbol,
    PortableLoanSummary Limit);
internal sealed record PortableTypedExport(string Symbol, int Function);
internal sealed record PortableTypedFunctionMap(string Module, string SourceDigest,
    IReadOnlyList<int> Functions);
internal readonly record struct PortableTypedLocalFunction(int Module, int Function);
internal sealed record PortableTypedBoundModule(PortableTypedFunctionMap Map,
    IReadOnlyList<PortableTypedFunction> Functions,
    IReadOnlyDictionary<int, PortableTypedLocalFunction> Imports);
internal sealed record PortableTypedLinkResult(PortableTypedBinaryPlan Plan,
    IReadOnlyList<PortableTypedFunctionMap> Maps,
    IReadOnlyList<PortableTypedBoundModule> Modules,
    PortableTypedLocalFunction Entry);

internal static class PortableTypedModuleLinker
{
    internal const int DerivedOriginFlag = 1 << 30;

    private sealed record Input(string Name, string Digest, PortableTypedBinaryPlan Plan,
        PortableTypedImport[] Imports, PortableTypedExport[] Exports);
    private sealed record BoundImport(int CallerModule, int Stub, int Provider, PortableLoanSummary Limit);

    internal static PortableTypedLinkResult Link(IEnumerable<PortableLinkInput> modules, string entryModule)
    {
        var supplied = modules.Take(257).ToArray();
        if (supplied.Length is < 1 or > 256 ||
            supplied.Sum(x => (long)x.Image.Length) > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Typed link module extent.");
        RequireName(entryModule);
        var inputs = supplied.Select(Read).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        if (inputs.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != inputs.Length)
            throw new InvalidDataException("Duplicate typed module identity.");
        int entry = Array.FindIndex(inputs, x => x.Name == entryModule);
        if (entry < 0) throw new InvalidDataException("Unknown typed link entry module.");
        if (inputs[entry].Plan.Entry == PortableTypedBinary.NoEntry)
            throw new InvalidDataException("Selected typed link root is a library, not an executable.");
        if (inputs.Sum(x => x.Plan.Functions.Sum(f => (long)f.Code.Count)) > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Linked typed instruction limit.");

        var maps = new int[inputs.Length][];
        int count = 0;
        for (int m = 0; m < inputs.Length; m++)
        {
            maps[m] = new int[inputs[m].Plan.Functions.Count];
            for (int f = 0; f < maps[m].Length; f++) maps[m][f] = count++;
        }

        var exports = new Dictionary<(string Module, string Symbol), (int Module, int Function)>();
        for (int m = 0; m < inputs.Length; m++)
        {
            var input = inputs[m];
            var stubs = input.Imports.Select(x => x.Stub).ToHashSet();
            foreach (var export in input.Exports)
            {
                RequireName(export.Symbol);
                if ((uint)export.Function >= (uint)input.Plan.Functions.Count || stubs.Contains(export.Function) ||
                    !exports.TryAdd((input.Name, export.Symbol), (m, export.Function)))
                    throw new InvalidDataException("Invalid or duplicate typed export.");
            }
        }

        // Resolve only explicitly named export slots from host-selected
        // modules. Private function indices cannot be used as imports.
        var bound = new List<BoundImport>();
        var resolved = new Dictionary<(int Module, int Stub), PortableTypedLocalFunction>();
        for (int m = 0; m < inputs.Length; m++)
        {
            var input = inputs[m];
            foreach (var import in input.Imports)
            {
                var stub = input.Plan.Functions[import.Stub];
                if (!exports.TryGetValue((import.Module, import.Symbol), out var target))
                    throw new InvalidDataException("Unresolved typed import.");
                var provider = inputs[target.Module].Plan.Functions[target.Function];
                if (stub.Result != provider.Result || stub.ArgumentCount != provider.ArgumentCount ||
                    !stub.Bindings.SequenceEqual(provider.Bindings.Take(provider.ArgumentCount)))
                    throw new InvalidDataException("Typed import signature mismatch.");
                int destination = maps[target.Module][target.Function];
                resolved.Add((m, import.Stub), new(target.Module, target.Function));
                bound.Add(new(m, import.Stub, destination, import.Limit));
            }
            // DecodeModule already verified consumer code against these contracts.
        }

        var functions = new PortableTypedFunction[count];
        for (int m = 0; m < inputs.Length; m++)
            for (int f = 0; f < maps[m].Length; f++)
            {
                var original = inputs[m].Plan.Functions[f];
                int module = m;
                functions[maps[m][f]] = original with
                {
                    Code = Array.AsReadOnly(original.Code.Select(ins =>
                        ins.Operation == Op.Call ? ins with
                        {
                            Argument = resolved.TryGetValue((module, ins.Argument), out var target)
                                ? maps[target.Module][target.Function] : maps[module][ins.Argument]
                        } : ins).ToArray())
                };
            }

        // Recompute the fixed point on the actual closed graph, including
        // recursive calls through module boundaries. No assumption becomes
        // runtime authority; the existing activation loan bank admits only
        // actual inferred effects and exact dynamic return identities.
        var summaries = PortableDesignationProvenance.InferModule(functions);
        foreach (var import in bound)
            RequireWithin(summaries[import.Provider], import.Limit);
        var result = new PortableTypedBinaryPlan(maps[entry][inputs[entry].Plan.Entry], Array.AsReadOnly(functions));
        var indexMaps = inputs.Select((x, m) => new PortableTypedFunctionMap(x.Name, x.Digest,
            Array.AsReadOnly(maps[m]))).ToArray();
        // Preserve decoded original function bodies; only the verification
        // projection above contains globally rebased CALL operands.
        var modulesByIndex = inputs.Select((x, m) => new PortableTypedBoundModule(indexMaps[m],
            x.Plan.Functions, new System.Collections.ObjectModel.ReadOnlyDictionary<int, PortableTypedLocalFunction>(
                x.Imports.ToDictionary(i => i.Stub, i => resolved[(m, i.Stub)])))).ToArray();
        return new(result, Array.AsReadOnly(indexMaps), Array.AsReadOnly(modulesByIndex),
            new(entry, inputs[entry].Plan.Entry));
    }

    private static Input Read(PortableLinkInput input)
    {
        RequireName(input.Module);
        byte[] image = input.Image.ToArray();
        var plan = PortableTypedBinary.DecodeModule(image);
        PortableNominalExecutionGate.RequireUnowned(plan.Functions, plan.AggregateContracts);
        if (plan.Topology is not null)
            throw new InvalidDataException("Closed process topology cannot be flattened by module linking.");
        return new(input.Module, Convert.ToHexString(SHA256.HashData(image)), plan,
            (plan.Imports ?? []).ToArray(), (plan.Exports ?? []).ToArray());
    }

    internal static IReadOnlyDictionary<int, PortableLoanSummary> ValidateContracts(PortableTypedBinaryPlan plan)
    {
        var imports = plan.Imports ?? [];
        var exports = plan.Exports ?? [];
        if (imports.Count > plan.Functions.Count || exports.Count > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Typed contract extent.");
        long budget = PortableTypedFlow.MaxEvidenceCells;
        var assumptions = new Dictionary<int, PortableLoanSummary>();
        foreach (var import in imports)
        {
            RequireName(import.Module); RequireName(import.Symbol);
            if ((uint)import.Stub >= (uint)plan.Functions.Count || import.Stub == plan.Entry ||
                !assumptions.TryAdd(import.Stub, import.Limit))
                throw new InvalidDataException("Invalid or duplicate typed import slot.");
            var stub = plan.Functions[import.Stub];
            if (stub.Code.Count != 1 || stub.Code[0] != new PortableTypedInstruction(Op.Trap) ||
                stub.Bindings.Count != stub.ArgumentCount)
                throw new InvalidDataException("Typed import must be a canonical signature-only trap stub.");
            RequireConventionalBoundary(stub);
            RequireLimit(stub, import.Limit);
            budget -= 1L + import.Limit.Access.Count + import.Limit.ReturnArguments.Count + import.Limit.DerivedReturns.Count;
            if (budget < 0) throw new InvalidDataException("Typed contract evidence limit.");
        }
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var export in exports)
        {
            RequireName(export.Symbol);
            if ((uint)export.Function >= (uint)plan.Functions.Count || assumptions.ContainsKey(export.Function) ||
                !symbols.Add(export.Symbol))
                throw new InvalidDataException("Invalid or duplicate typed export.");
            RequireConventionalBoundary(plan.Functions[export.Function]);
        }
        return assumptions;
    }

    internal static void RequireName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || name != name.Trim() ||
            name.Contains("::", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid typed module or symbol identity.");
    }

    // Intermodule medium effects need their own contract and temporal
    // resolution; the existing wire loan summary is contextual only.
    private static void RequireConventionalBoundary(PortableTypedFunction signature)
    {
        if (signature.Result.HasCommonDomains ||
            signature.Bindings.Take(signature.ArgumentCount).Any(t => t.HasCommonDomains))
            throw new InvalidDataException("Common-medium module boundary requires temporal effect contracts.");
    }

    private static void RequireLimit(PortableTypedFunction signature, PortableLoanSummary limit)
    {
        if (limit.Access.Count != signature.ArgumentCount ||
            (long)limit.ReturnArguments.Count + limit.DerivedReturns.Count > 64 ||
            limit.ReturnArguments.Distinct().Count() != limit.ReturnArguments.Count ||
            limit.DerivedReturns.Distinct().Count() != limit.DerivedReturns.Count)
            throw new InvalidDataException("Invalid typed boundary effect contract.");
        for (int i = 0; i < limit.Access.Count; i++)
            if ((limit.Access[i] & ~(PortableLoanAccess.Read | PortableLoanAccess.Write)) != 0 ||
                !signature.Bindings[i].IsDesignation && limit.Access[i] != PortableLoanAccess.None)
                throw new InvalidDataException("Invalid typed boundary access contract.");
        foreach (int i in limit.ReturnArguments)
            if ((uint)i >= (uint)signature.ArgumentCount || !signature.Result.IsDesignation ||
                !signature.Bindings[i].IsDesignation ||
                signature.Bindings[i].ToEntityType() != signature.Result.ToEntityType())
                throw new InvalidDataException("Invalid typed boundary return provenance contract.");
        foreach (int i in limit.DerivedReturns)
            if ((uint)i >= (uint)signature.ArgumentCount ||
                signature.Bindings[i].ToEntityType() is not EntityType.Designation
                    { Domain: EntityDomain.Contextual, Content: EntityType.Aggregate } ||
                signature.Result.ToEntityType() is not EntityType.Designation
                    { Domain: EntityDomain.Contextual, Content: not EntityType.Designation })
                throw new InvalidDataException("Invalid typed boundary derived return provenance contract.");
    }

    private static void RequireWithin(PortableLoanSummary actual, PortableLoanSummary limit)
    {
        for (int i = 0; i < actual.Access.Count; i++)
            if ((actual.Access[i] & ~limit.Access[i]) != 0)
                throw new InvalidDataException("Typed provider exceeds declared loan access.");
        if (actual.DerivedReturns.Any(i => !limit.DerivedReturns.Contains(i)) ||
            actual.ReturnArguments.Any(i => !limit.ReturnArguments.Contains(i)))
            throw new InvalidDataException("Typed provider exceeds declared return origins.");
    }
}
