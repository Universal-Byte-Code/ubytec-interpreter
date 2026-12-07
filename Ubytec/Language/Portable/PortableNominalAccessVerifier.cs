using Op = Ubytec.Language.Portable.PortableTypedOperation;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Independent instruction-level visibility checks on a stable,
/// host-selected executable image. This layer does not grant dynamic
/// storage authority or replace flow/provenance verification.</summary>
internal static class PortableNominalAccessVerifier
{
    internal static void Verify(ReadOnlySpan<byte> image, PortableSourceNominalContracts nominal,
        PortableNominalCodeOwnership ownership) => _ = Admit(image, nominal, ownership);

    // Return only the decoded, owned plan of the exact snapshot checked.
    // The executors must not decode caller-owned bytes again after admission.
    internal static PortableTypedBinaryPlan Admit(ReadOnlySpan<byte> image, PortableSourceNominalContracts nominal,
        PortableNominalCodeOwnership ownership)
    {
        if (image.IsEmpty || image.Length > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Nominal access verification image extent.");
        byte[] snapshot = image.ToArray();
        var residence = ownership.Admit(snapshot);
        var plan = PortableTypedBinary.DecodeModule(snapshot, nominal.Trusted);
        if (plan.AuthorityDigest is not null)
        {
            var descriptor = PortableModuleFormat.Decode(snapshot, nominal.Trusted)
                .GetRequiredSection(PortableModuleSectionKind.NominalAuthorityDescriptor);
            ownership.RequireDescriptor(PortableNominalAuthorityDescriptor.Decode(descriptor.Payload.Span));
        }
        if (plan.Topology is not null || plan.Imports is { Count: > 0 } || plan.Exports is { Count: > 0 })
            throw new InvalidDataException("Nominal access evidence requires a closed module.");
        var contracts = new PortableAggregateContractTable(plan.AggregateContracts ?? []);
        // Cache repeated descriptor/ordinal checks within one function.
        long budget = PortableTypedFlow.MaxEvidenceCells;
        var confinedSelections = new HashSet<(int Function, int Pc)>();
        for (int function = 0; function < plan.Functions.Count; function++)
        {
            _ = residence.OwnerOf(function);
            var checkedPaths = new Dictionary<(string, Op, int), bool>();
            bool Require(NominalTypeIdentity owner, string member)
            {
                if (--budget < 0 || !nominal.FieldVisibility.TryGetValue((owner, member), out var flags) ||
                    !residence.Allows(function, owner, flags))
                    throw new InvalidDataException("Nominal member access not established.");
                return flags is TypeModifiers.Private or TypeModifiers.Protected;
            }
            var code = plan.Functions[function].Code;
            var flow = PortableTypedFlow.Verify(plan.Functions, function);
            var replacements = new HashSet<string>(StringComparer.Ordinal);
            for (int pc = 0; pc < code.Count; pc++)
            {
                var ins = code[pc];
                if (--budget < 0) throw new InvalidDataException("Nominal access evidence limit.");
                // Whole-content mutation must not bypass field visibility.
                // Use the independently verified destination type, not a
                // guest annotation or the source expression's spelling.
                if (ins.Operation is Op.Store or Op.StoreResult && flow.TryGetValue(pc, out var stack) &&
                    stack[^2] is EntityType.Designation { Content: EntityType.Aggregate destination } &&
                    replacements.Add(destination.Fingerprint))
                {
                    var replaced = contracts.ResolveFingerprint(destination.Fingerprint);
                    foreach (var member in replaced.ConstructionMembers()) Require(member.Owner, member.Member);
                }
                if (ins.Operation == Op.Call && residence.OwnerOf(ins.Argument) is { } callee &&
                    !residence.Allows(function, callee, residence.VisibilityOf(ins.Argument)))
                    throw new InvalidDataException("Nominal callable access not established.");
                if (ins.AggregateContract is not { } contract) continue;
                var key = (contract.Fingerprint, ins.Operation, ins.Argument);
                bool selection = ins.Operation is Op.SelectElement or Op.SelectSubtree or Op.SelectElementDynamic;
                if (checkedPaths.TryGetValue(key, out bool priorConfined))
                {
                    if (selection && priorConfined) confinedSelections.Add((function, pc));
                    continue;
                }
                bool confined = false;
                switch (ins.Operation)
                {
                    case Op.Pack:
                        foreach (var member in contract.ConstructionMembers()) Require(member.Owner, member.Member);
                        break;
                    case Op.Project:
                    case Op.SelectElement:
                        foreach (var member in contract.MembersAlong(contract.PathForLeaf(ins.Argument)))
                            confined |= Require(member.Owner, member.Member);
                        break;
                    case Op.SelectSubtree:
                        foreach (var member in contract.MembersAlong(contract.SelectSubtree(ins.Argument).Steps))
                            confined |= Require(member.Owner, member.Member);
                        break;
                    case Op.SelectElementDynamic:
                        // Flow verification admits this only on a homogeneous
                        // scalar array, which has no nominal field boundary.
                        _ = contract.ArrayElementType;
                        break;
                    default:
                        throw new InvalidDataException("Aggregate instruction outside closed nominal access profile.");
                }
                checkedPaths.Add(key, confined);
                if (selection && confined) confinedSelections.Add((function, pc));
            }
        }
        if (confinedSelections.Count != 0 || residence.ConfinedLoans.Count != 0 || residence.ConfinedReturns.Count != 0)
            _ = PortableDesignationProvenance.InferModule(plan.Functions, confinedSelections: confinedSelections,
                confinedLoans: residence.ConfinedLoans, confinedReturns: residence.ConfinedReturns);
        return plan;
    }
}
