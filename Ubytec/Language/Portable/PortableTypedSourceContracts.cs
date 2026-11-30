using System.Text;
using System.Text.RegularExpressions;
using Ubytec.Language.AST;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Typed contract frontend. Signatures are parsed by the ordinary
/// function declaration parser, not reconstructed from scalar ABI carriers.
/// The native/legacy ModuleContracts grammar remains isolated.</summary>
internal static class PortableTypedSourceContracts
{
    internal sealed record Import(string Alias, string Module, string Symbol, PortableLoanSummary Limit);
    internal sealed record Export(string Function, string Symbol);
    private const string Name = @"[A-Za-z_][A-Za-z0-9_]{0,62}";
    private const string Type = @"(?:t_[A-Za-z0-9_]+|\[t_[A-Za-z0-9_]+:[1-9][0-9]{0,3}\])(?:&(?:\[[A-Za-z_][A-Za-z0-9_]{0,62}\])?)*";

    // Explicit effect annotations apply to argument positions, not storage
    // type modifiers. Return origins are zero-based argument ordinals.
    internal static byte[] Compile(string source, string? entry = "Main") =>
        CompileCore(source, entry, null);

    // The host chooses the declaration origin explicitly. Source author
    // metadata is not authentication and an arbitrary UBCM never creates trust.
    internal static (byte[] Image, PortableSourceNominalContracts Nominal) CompileNominal(
        string source, string authority, string entry = "Main")
    {
        var compiled = CompileNominalCore(source, authority, entry, admitRestricted: false);
        return (compiled.Image, compiled.Nominal);
    }

    // Only the host-selected compilation path issues this evidence. The
    // guest image carries no claim granting ownership to a function.
    internal static (byte[] Image, PortableSourceNominalContracts Nominal, PortableNominalCodeOwnership Ownership)
        CompileNominalOwned(string source, string authority, string entry = "Main",
            Func<IReadOnlyList<PortableTypedFunction>, IReadOnlyList<PortableNominalLoanGrant>>? selectLoans = null,
            Func<PortableNominalLoanRequest, PortableLoanAccess?>? authorizeLoan = null,
            Func<PortableNominalReturnRequest, IReadOnlyList<int>?>? authorizeReturn = null,
            Func<PortableNominalCapabilityDelegation, bool>? authorizeDelegation = null) =>
        CompileNominalCore(source, authority, entry, admitRestricted: true, selectLoans: selectLoans, authorizeLoan: authorizeLoan, authorizeReturn: authorizeReturn, authorizeDelegation: authorizeDelegation);

    private static (byte[] Image, PortableSourceNominalContracts Nominal, PortableNominalCodeOwnership Ownership)
        CompileNominalCore(string source, string authority, string entry, bool admitRestricted,
            Func<IReadOnlyList<PortableTypedFunction>, IReadOnlyList<PortableNominalLoanGrant>>? selectLoans = null,
            Func<PortableNominalLoanRequest, PortableLoanAccess?>? authorizeLoan = null,
            Func<PortableNominalReturnRequest, IReadOnlyList<int>?>? authorizeReturn = null,
            Func<PortableNominalCapabilityDelegation, bool>? authorizeDelegation = null)
    {
        var module = SourceCompiler.ParseReferenceDeclarations(source);
        var nominal = PortableSourceNominalContracts.Bind(module, authority, admitRestricted);
        var program = ManagedReferenceProgram.CompileModule(module, nominal: nominal);
        var requests = admitRestricted ? new List<PortableNominalLoanRequest>() : null;
        var returnRequests = admitRestricted ? new List<PortableNominalReturnRequest>() : null;
        var delegationRequests = admitRestricted ? new List<PortableNominalCapabilityDelegation>() : null;
        var plan = program.LowerTypedModule(entry, [], [], loanRequests: requests, returnRequests: returnRequests, delegationRequests: delegationRequests);
        // Exercise the canonical request codec and independent instruction
        // validation before consulting policy. The PMF critical section is
        // deliberately deferred until every unowned loader recognizes it.
        var descriptor = PortableNominalAuthorityDescriptor.FromRequests(requests ?? [],
            returnRequests ?? [], delegationRequests ?? []);
        PortableNominalAuthorityDescriptor.Decode(descriptor.Encode()).Verify(plan.Functions);
        byte[] image = PortableTypedBinary.EncodeModule(PortableModuleFormat.Encode(module), plan, nominal.Trusted);
        PortableBinaryVerifier.VerifyNominal(image, nominal.Trusted);
        // Only the trusted host may select grants after inspecting the
        // exact normalized call graph. No source annotation is a grant.
        var loans = (selectLoans?.Invoke(plan.Functions) ?? []).Take(PortableTypedFlow.MaxInstructions + 1).ToList();
        if (loans.Count > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Host loan grant limit.");
        var capabilityUses = new List<PortableNominalCapabilityUse>();
        foreach (var request in requests ?? [])
        {
            // The name is a request to the host's capability policy,
            // not a value, a permission bit, or an authority declaration.
            var limit = authorizeLoan?.Invoke(request);
            if (limit is null || loans.Count >= PortableTypedFlow.MaxInstructions)
                throw new InvalidDataException("Source loan authority not admitted.");
            loans.Add(new(request.Function, request.Pc, request.Argument, limit.Value));
            capabilityUses.Add(new(request.Function, request.Pc, request.Authority,
                PortableNominalCapabilityKind.Loan, request.Subject));
        }
        var returns = new List<PortableNominalReturnGrant>();
        foreach (var request in returnRequests ?? [])
        {
            var origins = authorizeReturn?.Invoke(request);
            if (origins is null || origins.Count is < 1 or > 64 ||
                origins.Count > PortableTypedFlow.MaxInstructions - returns.Count)
                throw new InvalidDataException("Source return authority not admitted.");
            foreach (int argument in origins)
                returns.Add(new(request.Function, request.Pc, argument));
            capabilityUses.Add(new(request.Function, request.Pc, request.Authority,
                PortableNominalCapabilityKind.Exposure, request.Subject));
        }
        foreach (var edge in delegationRequests ?? [])
            if (authorizeDelegation?.Invoke(edge) != true)
                throw new InvalidDataException("Source capability delegation not admitted.");
        var ownership = new PortableNominalCodeOwnership(image, plan.Functions.Count,
            authority, module.Name, module.Version, program.NominalOwners(), program.NominalCallableVisibility(), loans, returns, capabilityUses, delegationRequests);
        PortableNominalAccessVerifier.Verify(image, nominal, ownership);
        if (delegationRequests is { Count: > 0 })
            ownership.CreateRuntimeAuthority().RequirePlan(plan.Functions);
        return (image, nominal, ownership);
    }

    internal static byte[] CompileCore(string source, string? entry,
        IReadOnlyDictionary<string, PortableTypedInstruction>? intrinsics,
        PortableSourceMediumEnvironment? medium = null)
    {
        var body = new StringBuilder();
        var declarations = new StringBuilder();
        var imports = new List<Import>();
        var exports = new List<Export>();
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        bool moduleSeen = false;
        foreach (string line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Regex.IsMatch(line, @"^\s*(?:global\s+)?module\b")) moduleSeen = true;
            if (!Regex.IsMatch(line, @"^\s*(import|export)\b"))
            {
                body.AppendLine(line);
                continue;
            }
            if (moduleSeen) throw new InvalidDataException("Typed contracts must precede the module.");
            var import = Regex.Match(line,
                $@"^\s*import\s+({Name})\s+from\s+({Name})\.({Name})\s*\(([^)]*)\)\s*->\s*({Type})(?:\s+returns\s*\(([^)]*)\))?\s*$");
            if (import.Success)
            {
                string alias = import.Groups[1].Value;
                if (!aliases.Add(alias) || imports.Count >= 4096)
                    throw new InvalidDataException("Duplicate or excessive typed imports.");
                var arguments = import.Groups[4].Value.Trim().Length == 0
                    ? Array.Empty<string>() : import.Groups[4].Value.Split(',', StringSplitOptions.TrimEntries);
                if (arguments.Length > 4096) throw new InvalidDataException("Typed import argument limit.");
                var access = new PortableLoanAccess[arguments.Length];
                var signature = new string[arguments.Length];
                for (int i = 0; i < arguments.Length; i++)
                {
                    var parameter = Regex.Match(arguments[i], $@"^({Type})(?:\s+(read|write|readwrite|identity))?$");
                    if (!parameter.Success) throw new InvalidDataException("Invalid typed import parameter.");
                    string type = parameter.Groups[1].Value, effect = parameter.Groups[2].Value;
                    if (type.Contains('&') != (effect.Length != 0))
                        throw new InvalidDataException("Designation arguments require explicit access; ordinary arguments cannot declare loans.");
                    access[i] = effect switch
                    {
                        "read" => PortableLoanAccess.Read,
                        "write" => PortableLoanAccess.Write,
                        "readwrite" => PortableLoanAccess.Read | PortableLoanAccess.Write,
                        _ => PortableLoanAccess.None
                    };
                    signature[i] = type + " arg" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                string result = import.Groups[5].Value;
                if (result.Contains('&') != import.Groups[6].Success)
                    throw new InvalidDataException("Designation result requires an explicit returns clause.");
                string originText = import.Groups[6].Value.Trim();
                var origins = new List<int>();
                if (originText.Length != 0)
                    foreach (string item in originText.Split(',', StringSplitOptions.TrimEntries))
                    {
                        if (!int.TryParse(item, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out int origin))
                            throw new InvalidDataException("Invalid typed return origin.");
                        origins.Add(origin);
                    }
                imports.Add(new(alias, import.Groups[2].Value, import.Groups[3].Value,
                    new(Array.AsReadOnly(access), origins.AsReadOnly())));
                declarations.AppendLine($"func {alias}({string.Join(", ", signature)}) -> {result}");
                declarations.AppendLine("{\ntrap\n}");
                continue;
            }
            var export = Regex.Match(line, $@"^\s*export\s+({Name})\s+as\s+({Name})\s*$");
            if (!export.Success || exports.Count >= 4096 || !symbols.Add(export.Groups[2].Value))
                throw new InvalidDataException("Invalid or duplicate typed export.");
            exports.Add(new(export.Groups[1].Value, export.Groups[2].Value));
        }

        var module = SourceCompiler.ParseReferenceDeclarations(body.ToString());
        if (module.Functions.Any(f => aliases.Contains(f.Name)) || entry is not null && aliases.Contains(entry))
            throw new InvalidDataException("Typed import alias conflicts with a local function or entry.");
        if (imports.Count != 0)
        {
            var stubs = SourceCompiler.ParseReferenceDeclarations(
                "module (name:\"typed-imports\",version:\"0.1\",author:\"Ubytec\")\n{\n" +
                declarations + "\n}");
            module = new Module(module.Name, module.Version, module.Requires, module.Author,
                module.Fields, module.Properties, [.. module.Functions, .. stubs.Functions],
                module.Actions, module.Interfaces, module.Classes, module.Structs, module.Records,
                module.Enums, module.SubModules, module.ID, module.LocalContext, module.GlobalContext, module.Modifiers);
        }
        var program = ManagedReferenceProgram.CompileModule(module, medium);
        var plan = program.LowerTypedModule(entry, imports.AsReadOnly(), exports.AsReadOnly(), intrinsics);
        return PortableTypedBinary.EncodeModule(PortableModuleFormat.Encode(module), plan);
    }
}
