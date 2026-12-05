using Ubytec.Language.AST;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using SourceFunction = Ubytec.Language.HighLevel.Func;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;
using CellValue = Ubytec.Language.Operations.RuntimeCellValue;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Operations;

/// <summary>
/// Restricted source-level reference executor. It does not admit UBCM, expose
/// native addresses, or replace the scalar execution profiles. All functions
/// are type checked before any invocation. Structured control preserves
/// semantic evaluation stack types at every reachable join. Invocation identities are local to a fresh run.
/// </summary>
internal sealed partial class ManagedReferenceProgram
{
    private sealed record CapabilityDeclaration(PortableNominalCapabilityKind Kind, EntityType Subject);
    private sealed record Plan(string Name, FrameBindingLayout.Binding[] Bindings,
        IOpCode[] Body, ManagedControlFlow Flow, RuntimeFunctionPlan<SourceOperands, EntityType, EntityType?> Runtime,
        IReadOnlyDictionary<string, CapabilityDeclaration> Capabilities);

    // Constructor plans live in an internal namespace that cannot be
    // spelled as a source identifier or ordinary CALL target.
    private static string ConstructorName(Guid id) => "$ctor:" + id.ToString("N");
    private static string MethodName(Guid id, string name) => "$method:" + id.ToString("N") + ":" + name;

    private sealed record SourceOperands(ScalarExpressionFragment? Expression = null, Operand? Initial = null);
    private readonly Dictionary<string, Plan> plans;
    private readonly PortableSourceMediumEnvironment? medium;
    private readonly PortableSourceNominalContracts? nominal;
    private readonly Dictionary<string, PortableAggregateContract> aggregateContracts = new(StringComparer.Ordinal);
    private ManagedReferenceProgram(Dictionary<string, Plan> plans, PortableSourceMediumEnvironment? medium,
        PortableSourceNominalContracts? nominal)
    {
        this.plans = plans;
        this.medium = medium;
        this.nominal = nominal;
        foreach (var contract in nominal?.Trusted.Values ?? []) aggregateContracts.Add(contract.Fingerprint, contract);
    }

    internal static ManagedReferenceProgram Compile(string source)
    {
        return CompileModule(SourceCompiler.ParseReferenceDeclarations(source));
    }

    internal static ManagedReferenceProgram CompileModule(Ubytec.Language.HighLevel.Module module,
        PortableSourceMediumEnvironment? medium = null, PortableSourceNominalContracts? nominal = null)
    {
        Ubytec.Language.HighLevel.ConfidentialityGuard.RequireClearModule(module);
        if (module.Fields.Length != 0 || module.Properties.Length != 0 || module.Actions.Length != 0 ||
            ((module.Classes.Length != 0 || module.Structs.Length != 0 || module.Records.Length != 0) && nominal is null) ||
            module.Enums.Length != 0 || module.Interfaces.Length != 0 || module.SubModules.Length != 0 ||
            module.LocalContext is not null || module.GlobalContext is not null ||
            (module.Requires?.Length ?? 0) != 0)
            throw Invalid("Managed reference profile admits module-level functions only.");

        var plans = new Dictionary<string, Plan>(StringComparer.Ordinal);
        var program = new ManagedReferenceProgram(plans, medium, nominal);
        var functions = module.Functions.Select(f => (Name: f.Name, Function: f))
            .Concat((nominal?.Constructors ?? new Dictionary<Guid, SourceFunction>())
                .OrderBy(p => p.Key).Select(p => (Name: ConstructorName(p.Key), Function: p.Value)))
            .Concat((nominal?.Methods ?? new Dictionary<(Guid Owner, string Name), SourceFunction>())
                .OrderBy(p => p.Key.Owner).ThenBy(p => p.Key.Name, StringComparer.Ordinal)
                .Select(p => (Name: MethodName(p.Key.Owner, p.Key.Name), Function: p.Value))).ToArray();
        foreach (var (name, function) in functions)
        {
            if (function.Definition is null || function.Locals is not null)
                throw Invalid("Managed reference profile requires a body without nested contexts.");
            var bindings = FrameBindingLayout.Collect(function.Arguments, function.Locals, function.Definition);
            if (bindings.Any(b => b.Name == "this" || b.Name == "$this" &&
                (!name.StartsWith("$method:", StringComparison.Ordinal) || b.IsLocal)))
                throw Invalid("Reserved instance receiver binding.");
            var body = FunctionEmitter.Instructions(function.Definition).ToArray();
            var flow = ManagedControlFlow.Build(body);
            int[] sites = bindings.Select(binding => binding.IsLocal
                ? Array.FindIndex(body, op => op is VAR varOp && varOp.Variable.Name == binding.Name)
                : -1).ToArray();
            var contents = bindings.Select(binding => program.Declared(binding.Type)).ToArray();
            var lexical = new RuntimeLexicalPlan(
                Enumerable.Range(0, body.Length).Select(pc => flow.Regions(pc).ToArray()).ToArray(),
                sites, Enumerable.Range(0, body.Length).Select(pc =>
                    flow[pc].Kind == ManagedControlFlow.Kind.Next ? pc + 1 : flow[pc].Target).ToArray(),
                new int?[body.Length]);
            var instructions = body.Select((op, pc) => LowerCore(bindings, contents, flow, body, op, pc)).ToArray();
            var runtime = new RuntimeFunctionPlan<SourceOperands, EntityType, EntityType?>(
                checked((uint)plans.Count), instructions, contents, function.Arguments.Length,
                program.ResultType(function.ReturnType), lexical);
            var plan = new Plan(name, bindings, body, flow, runtime, program.DeclaredCapabilities(body));
            if (!plans.TryAdd(name, plan))
                throw Invalid($"Duplicate function '{name}'.");
        }
        foreach (var (name, function) in functions)
        {
            foreach (var type in plans[name].Bindings.Select(b => b.Type).Append(function.ReturnType))
                if (type.IsArray) program.RememberArray(type.Type, checked((int)type.FixedArraySize));
        }
        foreach (var contract in medium?.AggregateContracts ?? []) program.aggregateContracts.TryAdd(contract.Fingerprint, contract);
        foreach (Plan plan in plans.Values) program.Validate(plan);
        return program;
    }

    // Void is absence of a result, not an operand type or a fabricated cell.
    private EntityType? ResultType(UType type) =>
        type.Type == PrimitiveType.Void && type.DesignationDepth == 0 && type.Modifiers == TypeModifiers.None
            ? null : Declared(type);

    private EntityType Declared(UType type)
    {
        if (type.IsArray || type.Type == PrimitiveType.CustomType)
        {
            PortableAggregateContract contract;
            if (type.Type == PrimitiveType.CustomType)
            {
                if (nominal is null) throw Invalid("Nominal type requires an independently selected source catalog.");
                contract = nominal.Resolve(type);
            }
            else
            {
                if (type.Modifiers != TypeModifiers.IsArray ||
                    !FunctionCode.IsCellType(new UType(type.Type)) || type.FixedArraySize is < 1 or > 4096)
                    throw Invalid("Only nonnullable fixed scalar arrays are admitted in the typed source profile.");
                contract = ArrayContract(type.Type, checked((int)type.FixedArraySize));
            }
            EntityType result = new EntityType.Aggregate(contract.Fingerprint);
            if (type.DesignationDomains is null)
                for (int i = 0; i < type.DesignationDepth; i++) result = new EntityType.Designation(result);
            else
            {
                var layers = new Stack<DesignationDomainLayer>();
                for (var layer = type.DesignationDomains; layer is not null; layer = layer.Inner) layers.Push(layer);
                foreach (var layer in layers)
                    result = new EntityType.Designation(result, layer.Binder is Guid b ? new EntityDomain.CommonMedium(b) : EntityDomain.Local);
            }
            return result;
        }
        // Underlying scalar type is independent of designation depth.
        if (!FunctionCode.IsCellType(new UType(type.Type)) ||
            (type.Modifiers & ~(TypeModifiers.Const | TypeModifiers.ReadOnly)) != 0)
            throw Invalid($"Type '{type}' is outside the managed reference profile.");
        return EntityType.FromDeclared(type);
    }

    private Plan Find(string name) => plans.TryGetValue(name, out var plan)
        ? plan : throw Invalid($"Unknown function '{name}'.");

    private static int BindingIndex(FrameBindingLayout.Binding[] bindings, string name)
    {
        int index = Array.FindIndex(bindings, binding => binding.Name == name);
        return index >= 0 ? index : throw Invalid($"Unknown binding '{name}'.");
    }

    private static int VisibleBinding(Plan plan, string name, int pc)
    {
        int index = BindingIndex(plan.Bindings, name);
        if (!plan.Runtime.Lexical.IsVisible(index, pc))
            throw Invalid($"Binding '{name}' is not visible at this statement.");
        return index;
    }

    private PortableSourceMediumEnvironment.Individual? QualifiedDesignation(Plan plan, int pc,
        ScalarExpressionFragment expression)
    {
        if (medium is null || expression is not { Operator: "member", Value: { } member, Operands.Length: 1 } ||
            expression.Operands[0] is not { Operator: "symbol", Value: { } root, Operands.Length: 0 } ||
            !medium.Contains(root))
            return null;
        // The lexical name retains precedence over a namespace. An
        // unsupported lexical member must not resolve a shared individual.
        for (int i = 0; i < plan.Bindings.Length; i++)
            if (plan.Bindings[i].Name == root && plan.Runtime.Lexical.IsVisible(i, pc))
                return null;
        return medium.Resolve(root, member);
    }

    private static PortableAggregateContract ArrayContract(PrimitiveType primitive, int count) =>
        PortableAggregateContract.Bind(StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(primitive), 1), checked((ulong)count)),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());

    private PortableAggregateContract RememberArray(PrimitiveType primitive, int count)
    {
        if (count is < 1 or > PortableAggregateContract.MaxLeaves ||
            !PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false))
            throw Invalid("Unsupported fixed array content.");
        var contract = ArrayContract(primitive, count);
        if (!aggregateContracts.TryGetValue(contract.Fingerprint, out var existing))
        {
            if (aggregateContracts.Count >= PortableAggregateContractTable.MaxContracts)
                throw Invalid("Source aggregate contract limit.");
            aggregateContracts.Add(contract.Fingerprint, contract);
            return contract;
        }
        return existing;
    }

    private sealed record AggregateOperation(PortableAggregateContract Contract, int? Leaf, Plan? Constructor = null);

    private AggregateOperation? AggregateIntrinsic(Plan plan,
        ScalarExpressionFragment node, Func<ScalarExpressionFragment, EntityType> infer)
    {
        if (node.Value is not string name) return null;
        if (node.Operator is "new" or "construct")
        {
            var declaration = nominal?.Catalog.Declarations.SingleOrDefault(d => d.DisplayName == name)
                ?? throw Invalid($"Unknown or unadmitted nominal constructor '{name}'.");
            var id = declaration.Identity.DeclarationId;
            var target = nominal!.ByDeclaration[id];
            if (node.Operator == "construct")
            {
                if (!nominal.Constructors.ContainsKey(id) || plan.Name != ConstructorName(id))
                    throw Invalid("CONSTRUCT is restricted to the owning nominal initializer.");
            }
            else if (nominal.Constructors.ContainsKey(id))
            {
                var constructor = Find(ConstructorName(id));
                if (node.Operands.Length != constructor.Runtime.ArgumentCount)
                    throw Invalid("Nominal initializer argument count mismatch.");
                for (int i = 0; i < node.Operands.Length; i++)
                    if (infer(node.Operands[i]) != constructor.Runtime.Bindings[i])
                        throw Invalid("Nominal initializer argument type mismatch.");
                return new(target, null, constructor);
            }
            var fields = nominal.ConstructorFields[id];
            if (node.Operands.Length != fields.Count)
                throw Invalid("Nominal constructor requires one ordinary value per declared field.");
            for (int i = 0; i < fields.Count; i++)
            {
                var field = fields[i];
                var expected = Declared(field);
                if (expected is EntityType.Designation || infer(node.Operands[i]) != expected)
                    throw Invalid("Nominal constructor field type mismatch.");
                if (field.IsArray && field.Type != PrimitiveType.CustomType)
                    _ = RememberArray(field.Type, checked((int)field.FixedArraySize));
            }
            return new(target, null);
        }
        if (node.Operator != "call" || plans.ContainsKey(name) || name is not ("pack" or "project")) return null;
        if (node.Value == "pack")
        {
            if (node.Operands.Length is < 1 or > PortableAggregateContract.MaxLeaves ||
                infer(node.Operands[0]) is not EntityType.Ordinary first || first.Type.Modifiers != TypeModifiers.None ||
                node.Operands.Any(n => infer(n) != first))
                throw Invalid("PACK requires homogeneous ordinary scalar operands.");
            return new(RememberArray(first.Type.Type, node.Operands.Length), null);
        }
        if (node.Operands.Length != 2 || infer(node.Operands[0]) is not EntityType.Aggregate aggregate ||
            !aggregateContracts.TryGetValue(aggregate.Fingerprint, out var contract) ||
            node.Operands[1] is not { Operator: "value", Value: { } index, Operands.Length: 0 } ||
            !int.TryParse(index, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int leaf) ||
            (uint)leaf >= (uint)contract.CellCount)
            throw Invalid("PROJECT requires an ordinary aggregate and an in-range constant leaf ordinal.");
        return new(contract, leaf);
    }

    private sealed record AggregateSelection(PortableAggregateContract Contract, int? Leaf,
        EntityDomain Domain, ScalarExpressionFragment Root, ScalarExpressionFragment? DynamicIndex,
        int? Subtree = null, PortableAggregateContract? SelectedContract = null);

    private AggregateSelection? ElementSelector(Plan plan, int pc,
        ScalarExpressionFragment node, Func<ScalarExpressionFragment, EntityType> infer)
    {
        if (node.Operator is not ("member" or "index") || QualifiedDesignation(plan, pc, node) is not null)
            return null;

        // Resolve an entire scalar path against the original individual's
        // contract. Intermediate aggregates are not loaded, copied, or
        // granted separate authority just to reach a leaf.
        var selectors = new Stack<ScalarExpressionFragment>();
        var root = node;
        while (root.Operator is "member" or "index" && QualifiedDesignation(plan, pc, root) is null)
        {
            if (selectors.Count >= PortableAggregateContract.MaxDepth ||
                root.Operands.Length != (root.Operator == "member" ? 1 : 2))
                throw Invalid("Invalid aggregate selector path.");
            selectors.Push(root);
            root = root.Operands[0];
        }
        if (infer(root) is not EntityType.Designation { Content: EntityType.Aggregate aggregate } parent ||
            !aggregateContracts.TryGetValue(aggregate.Fingerprint, out var contract))
            throw Invalid("Component selection requires an aggregate designation.");

        var path = new List<PortableAggregateContract.Step>();
        foreach (var selector in selectors)
        {
            if (selector.Operator == "member")
            {
                if (selector.Value is not string field) throw Invalid("Missing aggregate field name.");
                path.Add(new PortableAggregateContract.Step.Field(field));
                continue;
            }

            var index = selector.Operands[1];
            try { RuntimeOperandTypes.RequireIndex(infer(index)); }
            catch (InvalidDataException error) { throw Invalid(error.Message); }
            if (index is { Operator: "value", Value: { } literal, Operands.Length: 0 } && ScalarLiterals.IsInteger(literal))
            {
                ulong ordinal = unchecked((ulong)ScalarLiterals.Cell(literal));
                if (ordinal > int.MaxValue) throw Invalid("Array index outside admitted extent.");
                path.Add(new PortableAggregateContract.Step.Index((int)ordinal));
                continue;
            }
            if (selectors.Count != 1)
                throw Invalid("Nested dynamic selection requires a separate aggregate path instruction.");
            try { _ = contract.ArrayElementType; }
            catch (InvalidDataException error) { throw Invalid(error.Message); }
            return new(contract, null, parent.Domain, root, index);
        }
        try
        {
            var selection = contract.Select(path);
            if (selection.Contract is not { } child)
                return new(contract, selection.Offset, parent.Domain, root, null);
            if (parent.Domain is not EntityDomain.Contextual)
                throw Invalid("Compound selection requires a contextual designation.");
            aggregateContracts.TryAdd(child.Fingerprint, child);
            return new(contract, null, parent.Domain, root, null, contract.SubtreeOrdinal(path), child);
        }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
    }

    private sealed record DynamicMemberCase(int Ordinal, int Selection, bool Compound);
    private sealed record DynamicMemberOperation(PortableAggregateContract Contract,
        EntityType.Designation Result, IReadOnlyList<DynamicMemberCase> Cases);

    private IReadOnlyDictionary<string, CapabilityDeclaration> DeclaredCapabilities(IOpCode[] body)
    {
        var declarations = new Dictionary<string, CapabilityDeclaration>(StringComparer.Ordinal);
        bool inPrelude = true;
        foreach (var instruction in body)
        {
            if (instruction is not StackOperations.POP { Expression: { Operator: "capability-declaration" } declaration })
            {
                inPrelude = false;
                continue;
            }
            if (nominal is null || !inPrelude || declaration.Value is not { Length: > 0 } name ||
                declaration.Operands.Length != 2 ||
                declaration.Operands[0] is not { Operator: "capability-kind", Operands.Length: 0 } kind)
                throw Invalid("Capability declarations require the nominal function prelude.");
            var operation = kind.Value switch
            {
                "loan" => PortableNominalCapabilityKind.Loan,
                "expose" => PortableNominalCapabilityKind.Exposure,
                _ => throw Invalid("Unknown capability declaration operation.")
            };
            var subject = new EntityType.Designation(ResolveStaticContentType(declaration.Operands[1]));
            if (!declarations.TryAdd(name, new(operation, subject)))
                throw Invalid("Duplicate capability declaration.");
        }
        return declarations;
    }

    private static void RequireDeclaredCapability(Plan plan, ScalarExpressionFragment application,
        PortableNominalCapabilityKind kind, EntityType subject)
    {
        // Existing implicit host request spelling remains available for
        // functions with no explicit declaration prelude. Opting in is
        // strict for all authority applications in the function.
        if (plan.Capabilities.Count == 0) return;
        string name = application.Operands[1].Value!;
        if (!plan.Capabilities.TryGetValue(name, out var declaration) ||
            declaration.Kind != kind || declaration.Subject != subject)
            throw Invalid("Capability use does not match an explicit scoped declaration.");
    }

    private EntityType ResolveStaticContentType(ScalarExpressionFragment operand)
    {
        if (operand is not { Operator: "symbol", Value: { } spelling, Operands.Length: 0 } ||
            !spelling.StartsWith("t_", StringComparison.OrdinalIgnoreCase))
            throw Invalid("Expected a static scalar or nominal content type spelling.");
        string name = spelling[2..];
        if (System.Enum.TryParse<PrimitiveType>(name, true, out var primitive) && System.Enum.IsDefined(primitive))
        {
            if (!FunctionCode.IsCellType(new UType(primitive)))
                throw Invalid("Expected an admitted scalar content type.");
            return EntityType.Of(primitive);
        }
        var declaration = nominal?.Catalog.Declarations.SingleOrDefault(d => d.DisplayName == name)
            ?? throw Invalid("Unknown nominal content type.");
        return new EntityType.Aggregate(nominal!.ByDeclaration[declaration.Identity.DeclarationId].Fingerprint);
    }

    private DynamicMemberOperation? DynamicMember(Plan plan, ScalarExpressionFragment node,
        Func<ScalarExpressionFragment, EntityType> infer)
    {
        if (node is not { Operator: "call", Value: "member" } || plans.ContainsKey("member"))
            return null;
        if (nominal is null || node.Operands.Length is not (2 or 3) ||
            infer(node.Operands[0]) is not EntityType.Designation
                { Domain: EntityDomain.Contextual, Content: EntityType.Aggregate aggregate } ||
            !aggregateContracts.TryGetValue(aggregate.Fingerprint, out var contract))
            throw Invalid("MEMBER requires a contextual nominal designation and an ordinal.");
        try { RuntimeOperandTypes.RequireIndex(infer(node.Operands[1])); }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
        var cases = new List<DynamicMemberCase>();
        EntityType? expected = node.Operands.Length == 3 ? ResolveStaticContentType(node.Operands[2]) : null;
        EntityType? result = expected;
        foreach (var member in contract.DirectMembers())
        {
            if (!nominal.FieldVisibility.TryGetValue((member.Owner, member.Name), out var flags))
                throw Invalid("Missing nominal member visibility.");
            // This is only a producer-side candidate filter. Every emitted
            // selection is independently rechecked against owned evidence.
            if (!CandidateVisible(plan, member.Owner.DeclarationId, flags)) continue;
            var path = new PortableAggregateContract.Step[] { new PortableAggregateContract.Step.Field(member.Name) };
            var selected = contract.Select(path);
            EntityType content;
            if (selected.Contract is { } child)
                content = new EntityType.Aggregate(child.Fingerprint);
            else content = EntityType.Of(contract.LeafType(selected.Offset));
            if (expected is not null && content != expected) continue;
            if (result is not null && result != content)
                throw Invalid("Dynamic MEMBER alternatives require an explicit exact content type filter.");
            result = content;
            if (selected.Contract is { } selectedChild)
            {
                aggregateContracts.TryAdd(selectedChild.Fingerprint, selectedChild);
                cases.Add(new(member.Ordinal, contract.SubtreeOrdinal(path), true));
            }
            else cases.Add(new(member.Ordinal, selected.Offset, false));
        }
        if (result is null || cases.Count == 0)
            throw Invalid("No visible nominal member alternatives of the requested type.");
        return new(contract, new EntityType.Designation(result), cases.AsReadOnly());
    }

    private static bool CandidateVisible(Plan plan, Guid owner, TypeModifiers flags) =>
        !PortableNominalVisibility.RequiresOwnedAdmission(flags) ||
        plan.Name == ConstructorName(owner) ||
        plan.Name.StartsWith("$method:" + owner.ToString("N") + ":", StringComparison.Ordinal);

    private sealed record DynamicInvokeOperation(EntityType? Result,
        IReadOnlyList<(int Ordinal, Plan Target)> Cases);

    private DynamicInvokeOperation? DynamicInvoke(Plan plan, ScalarExpressionFragment node,
        Func<ScalarExpressionFragment, EntityType> infer, bool allowVoid = false)
    {
        if (node is not { Operator: "call", Value: "invoke" } || plans.ContainsKey("invoke"))
            return null;
        if (nominal is null || node.Operands.Length < 2 ||
            infer(node.Operands[0]) is not EntityType.Designation
                { Domain: EntityDomain.Contextual, Content: EntityType.Aggregate aggregate })
            throw Invalid("INVOKE requires a contextual nominal receiver and a method ordinal.");
        try { RuntimeOperandTypes.RequireIndex(infer(node.Operands[1])); }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
        var owner = nominal.ByDeclaration.SingleOrDefault(p => p.Value.Fingerprint == aggregate.Fingerprint).Key;
        if (!nominal.ByDeclaration.ContainsKey(owner))
            throw Invalid("INVOKE requires an exact admitted nominal owner.");
        var supplied = new[] { infer(node.Operands[0]) }.Concat(node.Operands.Skip(2).Select(infer)).ToArray();
        // Ordinals match the canonical name order pinned by the nominal
        // definition digest, including inaccessible and incompatible methods.
        var methods = nominal.Methods.Where(p => p.Key.Owner == owner)
            .OrderBy(p => p.Key.Name, StringComparer.Ordinal).ToArray();
        var cases = new List<(int Ordinal, Plan Target)>();
        EntityType? result = null;
        for (int ordinal = 0; ordinal < methods.Length; ordinal++)
        {
            var method = methods[ordinal];
            if (!CandidateVisible(plan, owner, method.Value.Modifiers)) continue;
            var target = Find(MethodName(owner, method.Key.Name));
            if (target.Runtime.ArgumentCount != supplied.Length ||
                !target.Runtime.Bindings.Take(target.Runtime.ArgumentCount).SequenceEqual(supplied))
                continue;
            var targetResult = target.Runtime.Result;
            if (targetResult is null && !allowVoid)
                throw Invalid("Dynamic INVOKE expression requires a value or designation result.");
            if (cases.Count != 0 && result != targetResult)
                throw Invalid("Dynamic INVOKE alternatives require the same exact result contract.");
            result = targetResult;
            cases.Add((ordinal, target));
        }
        if (cases.Count == 0)
            throw Invalid("No visible nominal method alternatives match the exact argument signature.");
        return new(result, cases.AsReadOnly());
    }

    private Plan? InstanceMethod(ScalarExpressionFragment node, Func<ScalarExpressionFragment, EntityType> infer)
    {
        if (node.Operator != "method-call") return null;
        if (node.Value is not string name || node.Operands.Length == 0 ||
            infer(node.Operands[0]) is not EntityType.Designation { Content: EntityType.Aggregate aggregate, Domain: EntityDomain.Contextual })
            throw Invalid("Instance call requires a contextual nominal designation.");
        var owner = nominal?.ByDeclaration.SingleOrDefault(p => p.Value.Fingerprint == aggregate.Fingerprint).Key;
        if (owner is not Guid id || nominal is null || !nominal.Methods.ContainsKey((id, name)))
            throw Invalid($"Unknown nominal instance method '{name}'.");
        var target = Find(MethodName(id, name));
        if (target.Runtime.ArgumentCount != node.Operands.Length)
            throw Invalid("Instance method argument count mismatch.");
        for (int i = 0; i < node.Operands.Length; i++)
            if (target.Runtime.Bindings[i] != infer(node.Operands[i]))
                throw Invalid("Instance method argument type mismatch.");
        return target;
    }

    private EntityType InstanceReceiver(Plan plan)
    {
        if (!plan.Name.StartsWith("$method:", StringComparison.Ordinal) ||
            plan.Runtime.ArgumentCount == 0 || plan.Bindings[0].Name != "$this" ||
            plan.Runtime.Bindings[0] is not EntityType.Designation { Content: EntityType.Aggregate, Domain: EntityDomain.Contextual } receiver)
            throw Invalid("THIS requires an admitted instance method.");
        return receiver;
    }

    private EntityType LoanSubject(ScalarExpressionFragment node, Func<ScalarExpressionFragment, EntityType> infer)
    {
        if (nominal is null || node.Operands.Length != 2 ||
            node.Operands[1] is not { Operator: "authority", Value: not null, Operands.Length: 0 } ||
            infer(node.Operands[0]) is not EntityType.Designation { Domain: EntityDomain.Contextual } subject ||
            subject.Content is EntityType.Designation)
            throw Invalid("LEND requires a single-layer contextual designation and a named loan authority.");
        return subject;
    }

    private (IReadOnlyList<(string ParentName, string ChildName, PortableLoanAccess? Limit)> Bindings, Plan? Target,
        DynamicInvokeOperation? Dynamic) DelegatedCall(Plan plan, ScalarExpressionFragment node,
        Func<ScalarExpressionFragment, EntityType> infer, bool allowVoid = false)
    {
        if (nominal is null || node.Operands.Length < 3 || node.Operands.Length % 2 == 0 ||
            node.Operands[0] is not { Operator: "call" or "method-call", Value: { } function } invocation)
            throw Invalid("Delegation requires an owned nominal call and named capability bindings.");
        var dynamic = DynamicInvoke(plan, invocation, infer, allowVoid);
        Plan? target = dynamic is null
            ? InstanceMethod(invocation, infer) ?? Find(function) : null;
        if (target is not null)
        {
            if (!allowVoid && target.Runtime.Result is null)
                throw Invalid("Void delegated call cannot be used as a value.");
            if (target.Runtime.ArgumentCount != invocation.Operands.Length ||
                !target.Runtime.Bindings.Take(target.Runtime.ArgumentCount).SequenceEqual(invocation.Operands.Select(infer)))
                throw Invalid("Delegated call requires the exact argument signature.");
        }
        IReadOnlyList<Plan> targets = dynamic is null ? [target!] :
            dynamic.Cases.Select(c => c.Target).ToArray();
        var bindings = new List<(string ParentName, string ChildName, PortableLoanAccess? Limit)>();
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < node.Operands.Length; i += 2)
        {
            var source = node.Operands[i + 1];
            PortableLoanAccess? limit = null;
            if (source is { Operator: "authority-attenuation", Operands.Length: 1 })
            {
                limit = source.Value switch
                {
                    "read" => PortableLoanAccess.Read,
                    "write" => PortableLoanAccess.Write,
                    "readwrite" => PortableLoanAccess.Read | PortableLoanAccess.Write,
                    _ => throw Invalid("Unknown capability attenuation.")
                };
                source = source.Operands[0];
            }
            if (node.Operands[i] is not { Operator: "authority", Value: { } childName, Operands.Length: 0 } ||
                source is not { Operator: "authority", Value: { } parentName, Operands.Length: 0 } ||
                !plan.Capabilities.TryGetValue(parentName, out var parent) ||
                parent.Kind != PortableNominalCapabilityKind.Loan ||
                targets.Any(t => !t.Capabilities.TryGetValue(childName, out var child) || parent != child))
                throw Invalid("Delegation requires matching explicitly declared loan capabilities.");
            if (!destinations.Add(childName))
                throw Invalid("Duplicate delegated destination capability.");
            bindings.Add((parentName, childName, limit));
        }
        return (bindings.AsReadOnly(), target, dynamic);
    }

    private EntityType DelegatedResult(Plan plan, ScalarExpressionFragment node,
        Func<ScalarExpressionFragment, EntityType> infer)
    {
        _ = DelegatedCall(plan, node, infer);
        return infer(node.Operands[0]);
    }

    private EntityType CapabilityActiveType(Plan plan, ScalarExpressionFragment node)
    {
        if (nominal is null || node.Operands.Length != 1 ||
            node.Operands[0] is not { Operator: "authority", Value: { } name, Operands.Length: 0 } ||
            !plan.Capabilities.ContainsKey(name))
            throw Invalid("Capability query requires an explicitly declared local capability.");
        return EntityType.Of(PrimitiveType.Bool);
    }

    private EntityExpressionTypes Types(Plan plan, int pc) => new(
        name => plan.Runtime.Bindings[VisibleBinding(plan, name, pc)],
        callable: name =>
        {
            var target = Find(name);
            return new(target.Runtime.Bindings.Take(target.Runtime.ArgumentCount).ToArray(),
                target.Runtime.Result ?? throw Invalid("Void callable cannot be used as an expression."));
        }, qualifiedDesignation: node => QualifiedDesignation(plan, pc, node)?.Type.ToEntityType() as EntityType.Designation,
        special: (node, infer) => node.Operator == "capability-active" ? CapabilityActiveType(plan, node)
            : node.Operator == "delegate-call"
            ? DelegatedResult(plan, node, infer)
            : node.Operator == "this" ? InstanceReceiver(plan)
            : node.Operator == "lend" || nominal is not null && node.Operator == "authority-apply"
                ? LoanSubject(node, infer)
            : DynamicMember(plan, node, infer) is { } dynamicMember ? dynamicMember.Result
            : DynamicInvoke(plan, node, infer) is { } dynamicInvoke
                ? dynamicInvoke.Result ?? throw Invalid("Void dynamic call cannot be used as a value.")
            : InstanceMethod(node, infer) is { } method
            ? method.Runtime.Result ?? throw Invalid("Void instance method cannot be used as a value.")
            : ElementSelector(plan, pc, node, infer) is { } selection
            ? new EntityType.Designation(selection.SelectedContract is { } child
                ? new EntityType.Aggregate(child.Fingerprint)
                : EntityType.Of(selection.Leaf is int leafOrdinal ? selection.Contract.LeafType(leafOrdinal) : selection.Contract.ArrayElementType), selection.Domain)
            : AggregateIntrinsic(plan, node, infer) is { } operation
                ? operation.Leaf is int leaf ? EntityType.Of(operation.Contract.LeafType(leaf)) : new EntityType.Aggregate(operation.Contract.Fingerprint)
                : null);

    private static Operand Literal(string text)
    {
        var type = (EntityType.Ordinary)EntityExpressionTypes.ScalarLiteralType(text);
        return new Operand.Value(new CellValue(type.Type.Type, ScalarLiterals.Cell(text)));
    }

    private static CellValue Unary(string operation, CellValue value)
    {
        if (operation == "positive") return value;
        byte opcode = operation switch
        {
            "negative" => 0x27,
            "pre++" or "post++" => 0x25,
            "pre--" or "post--" => 0x26,
            _ => throw Invalid("Unsupported unary operation.")
        };
        return RuntimeCellOperand.UnaryValue(opcode, value, value.Type);
    }

    private static CellValue Binary(string operation, CellValue left, CellValue right)
    {
        PrimitiveType resultType = operation is "<" or "<=" or ">" or ">="
            ? PrimitiveType.Bool : left.Type;
        if (operation == "^")
            return RuntimeCellOperand.PowerValue(left, right, resultType);
        if (!RuntimeCellOperand.TryBinaryValue(
            ScalarExpressions.BinaryOpcode(operation, () => RuntimeCellOperand.IsUnsignedInteger(left.Type)),
            left, right, resultType, out var result))
            throw Invalid("Scalar arithmetic trap.");
        return result;
    }

    private static Operand Initial(IReadOnlyList<EntityType> contents, int index, VAR declaration)
    {
        if (contents[index] is not EntityType.Ordinary ordinary)
            throw Invalid("A designation binding requires an explicit typed initializer.");
        return RuntimeCellOperand.CanonicalizeTyped(RuntimeCellOperand.Typed(ordinary.Type.Type,
            unchecked((ulong)FunctionCode.InitialValue(ordinary.Type, declaration.Variable.Value))));
    }

    private static RuntimeInstructionSite<SourceOperands> LowerCore(FrameBindingLayout.Binding[] bindings,
        EntityType[] contents, ManagedControlFlow flow, IOpCode[] body, IOpCode op, int pc)
    {
        RuntimeInstructionSite<SourceOperands> Site(CoreInstruction operation,
            ScalarExpressionFragment? expression = null, Operand? initial = null) =>
            new(operation, new(expression, initial));
        var edge = flow[pc];
        if (edge.Kind == ManagedControlFlow.Kind.Branch)
            return Site(new(CoreInstructionKind.BranchFalse, edge.Target), edge.Predicate);
        if (edge.Kind == ManagedControlFlow.Kind.Jump)
            return new(new CoreInstruction(CoreInstructionKind.Jump, edge.Target), new(),
                ExitContract: edge.BlockExit is int blockExit ? ManagedControlFlow.Contract((BLOCK)body[blockExit]) : null);
        if (edge.Kind == ManagedControlFlow.Kind.Select)
            return new(new CoreInstruction(CoreInstructionKind.Select), new(edge.Predicate), edge.Selection);
        return op switch
        {
            VAR declaration => Site(new(CoreInstructionKind.Initialize, BindingIndex(bindings, declaration.Variable.Name)),
                declaration.Expression, declaration.Expression is null ? Initial(contents, BindingIndex(bindings, declaration.Variable.Name), declaration) : null),
            StackOperations.POP { Expression.Operator: "capability-declaration" } => Site(new(CoreInstructionKind.Nop)),
            StackOperations.POP { Expression: { } expr } => Site(new(CoreInstructionKind.Discard), expr),
            StackOperations.PUSH { Expression: { } expr } => Site(new(CoreInstructionKind.Push), expr),
            // Raw byte lists have no source type. Single literal provenance
            // is retained without adding any wire metadata.
            StackOperations.PUSH push => Site(new(CoreInstructionKind.Push),
                initial: RuntimeCellOperand.Typed(push.SourceType ?? PrimitiveType.Int64,
                    StackCode.DecodeImmediate(push.operands))),
            MemoryOperations.LOAD load => Site(new(CoreInstructionKind.Load),
                MemoryOperations.DesignationOperand(load.VariableName, load.AccessType, load.TargetExpression)),
            MemoryOperations.STORE store => Site(new(CoreInstructionKind.Store),
                MemoryOperations.DesignationOperand(store.VariableName, store.AccessType, store.TargetExpression)),
            RETURN ret => Site(new(CoreInstructionKind.Return), ret.Expression),
            FunctionOperations.CALL call => Site(new(CoreInstructionKind.Nop),
                call.ArgumentExpressions is { } arguments
                    ? new ScalarExpressionFragment("call", call.FunctionName, arguments) { Tokens = [] } : null),
            TRAP => Site(new(CoreInstructionKind.Trap)),
            BLOCK block => new(new CoreInstruction(CoreInstructionKind.Nop), new(),
                EnterContract: ManagedControlFlow.Contract(block)),
            LOOP or END or NOP or BRANCH => Site(new(CoreInstructionKind.Nop)),
            DEFAULT when flow.Regions(pc).Count > 1 &&
                flow[flow.Regions(pc)[^1]].Kind == ManagedControlFlow.Kind.Select =>
                Site(new(CoreInstructionKind.Nop)),
            DEFAULT => Site(new(CoreInstructionKind.Push), initial: RuntimeCellOperand.Typed(PrimitiveType.Int64, 1)),
            _ when CoreInstruction.IsStack(op.OpCode) => Site(new(CoreInstructionKind.Stack, op switch
            {
                StackOperations.DROP drop => drop.stackIndex,
                StackOperations.PICK pick => pick.n,
                StackOperations.ROLL roll => roll.n,
                _ => 0
            }, op.OpCode)),
            _ when RuntimeCellOperand.IsScalar(op.OpCode) => Site(new(CoreInstructionKind.Scalar, Opcode: op.OpCode)),
            _ => throw Invalid($"Instruction '{op.GetType().Name}' is outside the managed reference profile.")
        };
    }

    // The source profile admits ordinary 64-bit operands; the same opcode
    // semantics apply to untyped wire cells. The result type is an admission
    // decision, never encoded in an identity or inferred from a bit pattern.
    private static PrimitiveType ScalarResult(byte opcode, EntityType left, EntityType right)
    {
        try { return RuntimeOperandTypes.ScalarResult(opcode, left, right); }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
    }

    private void Validate(Plan plan)
    {
        var entries = new Dictionary<int, EntityType[]>();
        var pending = new Queue<int>();
        void Reach(int target, Stack<EntityType> state)
        {
            if (target == plan.Body.Length && plan.Runtime.Result is null)
            {
                if (state.Count != 0) throw Invalid("Unbalanced evaluation stack at implicit void RETURN.");
                return;
            }
            if (target < 0 || target >= plan.Body.Length)
                throw Invalid($"Function '{plan.Name}' has a reachable path without RETURN.");
            var snapshot = state.Reverse().ToArray();
            if (entries.TryGetValue(target, out var prior))
            {
                try { RuntimeOperandTypes.RequireJoin(prior, snapshot); }
                catch (InvalidDataException error) { throw Invalid(error.Message); }
            }
            else { entries.Add(target, snapshot); pending.Enqueue(target); }
        }
        Reach(0, new Stack<EntityType>());
        while (pending.TryDequeue(out int pc))
        {
            var types = Types(plan, pc);
            var stack = new Stack<EntityType>(entries[pc]);
            int floor = 0;
            foreach (int region in plan.Flow.Regions(pc))
                if (region >= 0 && plan.Body[region] is BLOCK { InputTypes: { } inputs })
                    floor = Math.Max(floor, entries[region].Length - inputs.Length);
            EntityType Pop() => stack.Count > floor ? stack.Pop() :
                throw Invalid("Evaluation stack underflow or protected BLOCK prefix.");
            static void RequireCell(EntityType type)
            {
                if (type is not EntityType.Ordinary ordinary || !FunctionCode.IsCellType(ordinary.Type))
                    throw Invalid("BLOCK conversion requires an ordinary scalar.");
            }
            IOpCode operation = plan.Body[pc];
            var edge = plan.Flow[pc];
            if (edge.Kind == ManagedControlFlow.Kind.Branch)
            {
                RequirePredicate(edge.Predicate is { } condition ? types.Infer(condition) : Pop());
                Reach(edge.Target, stack);
                Reach(pc + 1, stack);
                continue;
            }
            if (edge.Kind == ManagedControlFlow.Kind.Select)
            {
                RequirePredicate(edge.Predicate is { } selector ? types.Infer(selector) : Pop());
                foreach (int destination in edge.Selection!.Targets) Reach(destination, stack);
                continue;
            }
            if (edge.Kind == ManagedControlFlow.Kind.Jump)
            {
                if (edge.BlockExit is int blockExit)
                {
                    var contract = plan.Runtime.Instructions[pc].ExitContract!;
                    int prefix = entries[blockExit].Length - (contract.Inputs?.Count ?? 0);
                    int resultCount = contract.Result == PrimitiveType.Void ? 0 : 1;
                    if (stack.Count != prefix + resultCount)
                        throw Invalid("BLOCK exit has incompatible evaluation stack depth.");
                    if (resultCount != 0)
                    {
                        // A nonlocal exit completes the destination, not a
                        // stack operation in an abandoned intermediate block.
                        RequireCell(stack.Pop());
                        stack.Push(EntityType.Of(contract.Result));
                    }
                }
                if (edge.TransferOwner is int owner)
                {
                    // WHILE consumes its predicate. A back edge must replenish
                    // it; an exit must preserve the post-consumption prefix.
                    var expected = entries[owner];
                    if (edge.Target != owner && plan.Body[owner] is (WHILE { Condition: null } or SWITCH { Expression: null }))
                        expected = expected[..^1];
                    if (!expected.SequenceEqual(stack.Reverse()))
                        throw Invalid("Loop transfer changes evaluation stack types.");
                }
                Reach(edge.Target, stack);
                continue;
            }
            switch (operation)
            {
                case BLOCK:
                {
                    var contract = plan.Runtime.Instructions[pc].EnterContract;
                    if (contract?.Inputs is not { } inputs) break;
                    if (stack.Count - floor < inputs.Count) throw Invalid("BLOCK input underflow.");
                    for (int i = inputs.Count - 1; i >= 0; i--) RequireCell(Pop());
                    foreach (var type in inputs) stack.Push(EntityType.Of(type));
                    break;
                }
                case VAR declaration:
                {
                    int index = BindingIndex(plan.Bindings, declaration.Variable.Name);
                    if (declaration.Expression is { } expression)
                        types.RequireAssignable(plan.Runtime.Bindings[index], types.Infer(expression));
                    else
                        _ = Initial(plan.Runtime.Bindings, index, declaration);
                    break;
                }
                case StackOperations.POP { Expression.Operator: "capability-declaration" }:
                    break;
                case StackOperations.POP { Expression: { Operator: "capability-surrender", Value: { } name, Operands.Length: 0 } }:
                    if (nominal is null || !plan.Capabilities.ContainsKey(name))
                        throw Invalid("Surrender requires an explicitly declared local capability.");
                    break;
                case StackOperations.POP { Expression: { Operator: "delegate-call" } delegation }:
                    _ = DelegatedCall(plan, delegation, types.Infer, allowVoid: true);
                    break;
                case StackOperations.POP { Expression: { Operator: "method-call" } methodCall }:
                    _ = InstanceMethod(methodCall, types.Infer);
                    break;
                case StackOperations.POP { Expression: { } expression } when ScalarExpressions.IsMutation(expression):
                    _ = types.Infer(expression);
                    break;
                case StackOperations.PUSH:
                {
                    var payload = plan.Runtime.Instructions[pc].Payload;
                    stack.Push(payload.Expression is { } expression ? types.Infer(expression) :
                        EntityType.Of(((Operand.Value)payload.Initial!).Content.Type));
                    break;
                }
                case MemoryOperations.LOAD load:
                    stack.Push(EntityExpressionTypes.Load(types.Infer(MemoryOperations.DesignationOperand(
                        load.VariableName, load.AccessType, load.TargetExpression))));
                    break;
                case MemoryOperations.STORE store:
                    _ = types.Store(types.Infer(MemoryOperations.DesignationOperand(
                        store.VariableName, store.AccessType, store.TargetExpression)), Pop());
                    break;
                case FunctionOperations.CALL call:
                {
                    var target = Find(call.FunctionName);
                    var expected = target.Runtime.Bindings.Take(target.Runtime.ArgumentCount).ToArray();
                    if (call.ArgumentExpressions is { } args)
                    {
                        if (args.Length != expected.Length) throw Invalid("Callable argument count mismatch.");
                        for (int i = 0; i < args.Length; i++)
                            types.RequireAssignable(expected[i], types.Infer(args[i]));
                    }
                    else
                        for (int i = expected.Length - 1; i >= 0; i--)
                            types.RequireAssignable(expected[i], Pop());
                    if (target.Runtime.Result is { } result) stack.Push(result);
                    break;
                }
                case RETURN ret:
                    if (ret.BlockType is { } explicitType && ResultType(explicitType) != plan.Runtime.Result)
                        throw Invalid("RETURN type differs from function result contract.");
                    if (plan.Runtime.Result is { } expectedResult)
                        types.RequireAssignable(expectedResult, ret.Expression is { } returnExpression
                            ? types.Infer(returnExpression) : Pop());
                    else if (ret.Expression is not null) throw Invalid("Void RETURN cannot produce a value.");
                    if (stack.Count != 0) throw Invalid("Unbalanced evaluation stack at RETURN.");
                    continue;
                case TRAP:
                    // A trap is terminal in the static control graph, not a
                    // RETURN and not a reachable fallthrough.
                    continue;
                case DEFAULT:
                    if (plan.Runtime.Instructions[pc].Operation!.Value.Kind == CoreInstructionKind.Push)
                        stack.Push(EntityType.Of(PrimitiveType.Int64));
                    break;
                case LOOP or END or NOP or BRANCH:
                    break;
                case IOpCode scalar when RuntimeCellOperand.IsScalar(scalar.OpCode):
                {
                    var values = stack.Reverse().ToList();
                    try { RuntimeOperandTypes.ApplyScalar(values, scalar.OpCode, floor); }
                    catch (InvalidDataException error) { throw Invalid(error.Message); }
                    stack = new Stack<EntityType>(values);
                    break;
                }
                case IOpCode op when CoreInstruction.IsStack(op.OpCode):
                {
                    var values = stack.Reverse().ToList();
                    try { RuntimeOperandTypes.ApplyStack(values, op.OpCode,
                        plan.Runtime.Instructions[pc].Operation!.Value.Argument, floor); }
                    catch (InvalidDataException error) { throw Invalid(error.Message); }
                    stack = new Stack<EntityType>(values);
                    break;
                }
                default:
                    throw Invalid($"Instruction '{operation.GetType().Name}' is outside the managed reference profile.");
            }
            Reach(pc + 1, stack);
        }
    }

    private static void RequirePredicate(EntityType type)
    {
        try { RuntimeOperandTypes.RequirePredicate(type); }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
    }

    internal sealed record ObservedResult(CellValue Result, PortableTemporalSnapshot Snapshot,
        IReadOnlyList<PortablePublishedEvent> Events) : IDisposable
    {
        public void Dispose() => Snapshot.Dispose();
    }

    internal CellValue Run(string entry = "Main", int fuel = 100_000, int maxDepth = 128)
    {
        using var observed = RunObserved(entry, fuel, maxDepth);
        return observed.Result;
    }

    internal sealed record ContextResult(PortableRuntimeContextId Context, CellValue? Result, SyntaxException? Fault);
    internal sealed record ObservedSession(IReadOnlyList<ContextResult> Results,
        PortableTemporalSnapshot Snapshot, IReadOnlyList<PortablePublishedEvent> Events) : IDisposable
    {
        public void Dispose() => Snapshot.Dispose();
    }

    internal ObservedResult RunObserved(string entry = "Main", int fuel = 100_000, int maxDepth = 128)
    {
        var session = RunContexts([entry], fuel, maxDepth);
        try
        {
            var result = session.Results[0];
            if (result.Fault is { } fault) throw fault;
            // Transfer snapshot ownership to the successful observation.
            return new(result.Result ?? throw Invalid("Value observation requires a non-void entry."),
                session.Snapshot, session.Events);
        }
        catch { session.Dispose(); throw; }
    }

    internal ObservedSession RunContexts(IReadOnlyList<string> entries, int fuel = 100_000,
        int maxDepth = 128, int quantum = 16, bool parallelPreparation = false)
    {
        if (fuel <= 0 || maxDepth is <= 0 or > 128 || quantum <= 0 || entries.Count is <= 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(fuel));
        if (aggregateContracts.Count != 0) throw Invalid("Aggregate source execution requires the typed executor.");
        if (medium is not null || plans.Values.Any(p => p.Bindings.Any(b => b.Type.DesignationDomains is not null) ||
            PortableEntityTypeEntry.FromSemantic(p.Runtime.Result).HasCommonDomains))
            throw Invalid("Common-medium source designations require the typed temporal process executor.");
        var roots = entries.Select(Find).ToArray();
        if (roots.Any(plan => plan.Runtime.ArgumentCount != 0 || plan.Runtime.Result is EntityType.Designation))
            throw Invalid("Entry requires zero arguments and an ordinary or void result.");
        // A charged turn creates at most one scope or activation. Cleanup
        // consumes at most one further turn per such creation, plus fault and termination.
        using var coordinator = new PortableTemporalCoordinator(
            maxEvents: checked(entries.Count * (3 * fuel + 8)), maxContexts: entries.Count);
        var ordered = plans.Values.OrderBy(plan => plan.Runtime.FunctionIndex).ToArray();
        var loaded = coordinator.Identity.RegisterManagedSource(
            ordered.Select(plan => checked((uint)plan.Runtime.Bindings.Count)).ToArray(),
            ordered.Select(plan => plan.Runtime.Instructions.Count).ToArray());
        var session = RuntimeExecutionSession.Run(coordinator, loaded, roots,
            (context, root) => new Execution(this, coordinator, loaded, context, root, fuel, maxDepth, quantum),
            state => state.Prepare(), (key, state, proposal) => state.Turn(key, proposal),
            state => state.Outcome, parallelPreparation);
        return new(session.Results, session.Snapshot, session.Events);
    }

    private sealed class Frame(Plan plan, IReadOnlyList<Operand> arguments) : RuntimeFrame<Plan, Operand>(plan, arguments)
    {
        internal PortableActivationId LiveActivation => Activation
            ?? throw Invalid("Activation has not entered.");
        internal RuntimeEntityAuthority Authority = null!;
        internal EntityEvaluation<Id, CellValue>.Continuation? Pending;
        internal Id IdAt(int index) => Owned.TryGetValue(index, out var id)
            ? id : throw Invalid("Binding has no live scope instance.");
        internal EntityAccess Access(Id id) => Authority.Access(id);
    }

    private sealed class Execution
    {
        private readonly ManagedReferenceProgram program;
        private readonly PortableTemporalCoordinator coordinator;
        private readonly PortableLoadedInstanceId loaded;
        private readonly Plan root;
        private readonly HashSet<Id> live = [];
        private readonly EntityBindingStorage<Id, CellValue> storage;
        private int fuel;
        private readonly int maxDepth;
        private readonly int quantum;
        private readonly RuntimeExecutionContext<Frame, Operand> execution = new();
        private RuntimeActivations<Frame> frames => execution.Frames;
        private SyntaxException? fault;
        internal PortableRuntimeContextId Context { get; }
        internal ContextResult Outcome => new(Context, (execution.Result as Operand.Value)?.Content, fault);

        internal Execution(ManagedReferenceProgram program, PortableTemporalCoordinator coordinator,
            PortableLoadedInstanceId loaded, PortableRuntimeContextId context, Plan root,
            int fuel, int maxDepth, int quantum)
        {
            this.program = program;
            this.coordinator = coordinator;
            this.loaded = loaded;
            Context = context;
            this.root = root;
            this.fuel = fuel;
            this.maxDepth = maxDepth;
            this.quantum = quantum;
            storage = new(id => live.Contains(id) && coordinator.Identity.IsScopeLive(id.Scope),
                value => EntityType.Of(value.Type));
        }

        internal sealed record SourceBoundary(bool Statement, int ExpressionSteps,
            EntityEvaluation<Id, CellValue>.Continuation? Pending, SyntaxException? Error);

        private static RuntimePreparedTurn<Plan, Operand, EntityBindingStorage<Id, CellValue>.PreparedUpdate, SourceBoundary> Proposal(RuntimeTurnDecision decision,
            bool Statement = false, int ExpressionSteps = 0,
            EntityEvaluation<Id, CellValue>.Continuation? Pending = null,
            EntityBindingStorage<Id, CellValue>.PreparedUpdate? Bindings = null,
            RuntimePreparedFrame<Operand>? Workspace = null, bool Returning = false, Operand? Result = null,
            SyntaxException? Error = null, RuntimeCall<Plan, Operand>? Invocation = null) =>
            new(Returning ? new(RuntimeTurnKind.ReturnPending) : decision,
                new(Statement, ExpressionSteps, Pending, Error), workspace: Workspace,
                bindings: Bindings, result: Result, invocation: Invocation);

        internal RuntimePreparedTurn<Plan, Operand, EntityBindingStorage<Id, CellValue>.PreparedUpdate, SourceBoundary> Prepare()
        {
            var decision = execution.PlanTurn<Plan>(frame => frame,
                frame => new(frame.Pending is null && frame.Pc < frame.Plan.Runtime.Instructions.Count
                    ? frame.Plan.Runtime.Lexical.Regions[frame.Pc] : null,
                    ImplicitReturn: frame.Pc == frame.Plan.Runtime.Instructions.Count && frame.Plan.Runtime.Result is null));
            if (decision.Kind != RuntimeTurnKind.Execute || fuel <= 0)
                return Proposal(decision, Result: decision.Kind == RuntimeTurnKind.Return ? frames.Peek().Returned : null);
            var frame = frames.Peek();
            bool statement = frame.Pending is null && frame.Pc < frame.Plan.Runtime.Instructions.Count;
            try
            {
                if (frame.Pending?.PendingCall is { } request)
                {
                    var invocation = new RuntimeCall<Plan, Operand>(program.Find(request.Function), request.Arguments);
                    if (frames.Count >= maxDepth || invocation.Arguments.Count != invocation.Target.Runtime.ArgumentCount)
                        throw Invalid("Invocation depth or argument count exceeds the admitted contract.");
                    return Proposal(new(RuntimeTurnKind.Call), Invocation: invocation);
                }
                if (frame.Pc >= frame.Plan.Runtime.Instructions.Count) throw Invalid("Missing return.");
                var bindings = storage.PrepareUpdate();
                var evaluator = CreateEvaluator(frame, bindings);
                var instruction = frame.Plan.Runtime.Instructions[frame.Pc];
                var directCall = frame.Plan.Body[frame.Pc] is FunctionOperations.CALL call ? call : (FunctionOperations.CALL?)null;
                if (frame.Pending is null && directCall is { ArgumentExpressions: null } stackCall)
                {
                    var target = program.Find(stackCall.FunctionName);
                    var callWorkspace = frame.OpenWorkspace();
                    int count = target.Runtime.ArgumentCount;
                    int first = callWorkspace.Stack.Count - count;
                    if (first < 0) throw Invalid("Callable argument stack underflow.");
                    var args = new Operand[count];
                    for (int i = 0; i < count; i++) args[i] = callWorkspace.Stack[first + i];
                    for (int i = 0; i < count; i++) callWorkspace.Stack.RemoveAt(callWorkspace.Stack.Count - 1);
                    return Proposal(decision, Statement: true,
                        Pending: EntityEvaluation<Id, CellValue>.Continuation.ForCall(stackCall.FunctionName, args),
                        Workspace: callWorkspace.Seal(frame.Pc));
                }
                if (frame.Pending is null && instruction.Payload.Expression is { } expression)
                    return Proposal(decision, Statement: true, Pending: evaluator.Begin(expression));
                var pending = frame.Pending?.Fork();
                int steps = pending?.Advance(evaluator, quantum) ?? 0;
                if (pending is { Complete: false })
                    return Proposal(decision, ExpressionSteps: steps, Pending: pending, Bindings: bindings);
                var workspace = frame.OpenWorkspace();
                bool voidCall = directCall is { } direct && program.Find(direct.FunctionName).Runtime.Result is null;
                var operand = pending is null ? instruction.Payload.Initial : voidCall ? null : pending.Result;
                var prepared = PrepareStatement(frame, workspace, evaluator, bindings, operand);
                return Proposal(decision, statement, steps, Bindings: bindings,
                    Workspace: workspace.Seal(prepared.Returning ? frame.Pc : prepared.NextPc),
                    Returning: prepared.Returning, Result: prepared.Result);
            }
            catch (SyntaxException error)
            {
                // Failed proposals expose neither the copied continuation nor
                // their private binding writes. Retain statement admission
                // ordering for the separate source fault boundary.
                return Proposal(decision, Statement: statement, Error: error);
            }
        }

        internal void Turn(PortableTurnKey key, RuntimePreparedTurn<Plan, Operand, EntityBindingStorage<Id, CellValue>.PreparedUpdate, SourceBoundary> proposal)
        {
            var decision = proposal.Decision;
            var boundary = proposal.Metadata;
            int before = coordinator.Events.Count;
            bool cleanup = decision.Kind is RuntimeTurnKind.Fault or RuntimeTurnKind.Terminate ||
                execution.Phase == RuntimeExecutionPhase.Aborting;
            try
            {
                if (!cleanup)
                {
                    Charge();
                    if (frames.TryPeek(out var frame) && frame.Returning &&
                        frame.Returned is Operand.Designation target &&
                        (!live.Contains(target.Identity) || target.Identity.Activation == frame.LiveActivation))
                        throw Invalid("Cannot return a retired or activation-owned designation.");
                }
                execution.CommitTurn(proposal, frame => frame, maxDepth,
                    () => CreateFrame(key, new RuntimeCall<Plan, Operand>(root, [])),
                    _ => throw Invalid("Source activation must enter at invocation admission."),
                    (frame, step) =>
                    {
                        CommitScope(key, frame, step);
                        if (execution.Phase != RuntimeExecutionPhase.Aborting && frame.Arguments is { } args)
                        {
                            frame.Authority.AdmitSourceLoans(frames.Count > 1 ? frames.Caller.Authority : null,
                                args.Select(value => value is Operand.Designation designation
                                    ? (Id?)designation.Identity : null).ToArray());
                            for (int i = 0; i < args.Count; i++)
                                storage.Initialize(frame.IdAt(i), RuntimeCellOperand.CanonicalizeTyped(args[i]));
                            frame.CompleteEntry();
                        }
                    },
                    frame =>
                    {
                        if (decision.Kind == RuntimeTurnKind.Call) return;
                        if (boundary.Statement)
                            coordinator.AdmitSourceStatement(key, frame.LiveActivation, frame.Pc);
                        if (boundary.Error is { } error) throw error;
                        proposal.ApplyState(frame, update => update.Validate(storage), update => update.Commit(storage));
                        frame.Pending = boundary.Pending;
                        if (!boundary.Statement)
                            coordinator.RecordSourceExpression(key, frame.LiveActivation, boundary.ExpressionSteps);
                    },
                    call => CreateFrame(key, call),
                    (caller, result) =>
                    {
                        if (result is null) caller.Pending!.ResumeVoid();
                        else caller.Pending!.Resume(result);
                    },
                    (caller, result) =>
                    {
                        if (caller.Pending?.PendingCall is not { } request)
                            throw Invalid("Call continuation is missing.");
                        var target = program.Find(request.Function);
                        if ((result is null) != (target.Runtime.Result is null))
                            throw Invalid("Callable result arity differs from its admitted contract.");
                        if (result is null && (caller.Plan.Body[caller.Pc] is not FunctionOperations.CALL ||
                            !caller.Pending.CanResumeVoid))
                            throw Invalid("Expression call requires one result.");
                    },
                    (frame, aborted) =>
                    {
                        coordinator.LeaveSource(key, frame.LiveActivation, aborted);
                        frame.Authority.Close();
                    },
                    () => coordinator.RecordSourceFault(key),
                    () => coordinator.TerminateSource(key, fault is not null));
            }
            catch (SyntaxException error) when (!cleanup)
            {
                // A statement/entry may have already published its boundary.
                // Publish a distinct fault on the next turn in that case.
                fault = error;
                execution.RequestFault();
                if (coordinator.Events.Count == before)
                {
                    coordinator.RecordSourceFault(key);
                    execution.CommitFault();
                }
            }
        }

        private void Charge()
        {
            if (fuel <= 0) throw Invalid("Managed reference execution fuel exhausted.");
            fuel--;
        }

        // Exactly one scope transition per turn, in lexical LIFO order.
        private void CommitScope(PortableTurnKey key, Frame frame, RuntimeScopeStep transition)
        {
            frame.ScopeStack.Commit(transition,
                _ => coordinator.EnterScope(key, frame.LiveActivation),
                (_, instance) =>
                {
                    coordinator.LeaveScope(key, instance);
                    foreach (int index in frame.Owned.Where(pair => pair.Value.Scope == instance)
                        .Select(pair => pair.Key).ToArray())
                    {
                        Id id = frame.Owned[index];
                        frame.Owned.Remove(index);
                        frame.Authority.RetireOwned(id);
                        live.Remove(id);
                        storage.Retire(id);
                    }
                },
                (region, instance) =>
                {
                    for (int i = 0; i < frame.Plan.Bindings.Length; i++)
                    {
                        if (frame.Plan.Runtime.Lexical.Owner(i)[^1] != region) continue;
                        Id id = coordinator.Identity.ResolveScopedBindingIdentity(instance, checked((uint)i));
                        frame.Owned.Add(i, id);
                        live.Add(id);
                        storage.Declare(id, frame.Plan.Runtime.Bindings[i], frame.Plan.Bindings[i].ReadOnly);
                        frame.Authority.AdmitOwned(id, frame.Plan.Bindings[i].ReadOnly);
                    }
                });
        }

        private Frame CreateFrame(PortableTurnKey key, RuntimeCall<Plan, Operand> call)
        {
            var plan = call.Target;
            if (frames.Count >= maxDepth || call.Arguments.Count != plan.Runtime.ArgumentCount)
                throw Invalid("Invocation depth or argument count exceeds the admitted contract.");
            var frame = new Frame(plan, call.Arguments)
            {
                Activation = coordinator.EnterSource(key, loaded, plan.Runtime.FunctionIndex)
            };
            frame.Authority = new RuntimeEntityAuthority(coordinator.Identity, frame.LiveActivation, live.Contains);
            return frame;
        }

        private static EntityEvaluation<Id, CellValue> CreateEvaluator(Frame frame,
            EntityBindingStorage<Id, CellValue>.PreparedUpdate bindings) => new(
                name => frame.IdAt(VisibleBinding(frame.Plan, name, frame.Pc)),
                id => bindings.Read(id, frame.Access),
                (id, value) => bindings.Write(id, RuntimeCellOperand.CanonicalizeTyped(value), frame.Access),
                text => ((Operand.Value)Literal(text)).Content,
                b => new CellValue(PrimitiveType.Bool, b ? 1 : 0),
                (a, b) => a == b, (a, b) => a == b,
                unary: Unary, binary: Binary, truth: value => value.Bits != 0);

        private static RuntimeInstructionResult<Operand> PrepareStatement(Frame frame,
            RuntimeInstructionWorkspace<Operand> workspace, EntityEvaluation<Id, CellValue> evaluator,
            EntityBindingStorage<Id, CellValue>.PreparedUpdate bindings, Operand? operand)
        {
            int pc = frame.Pc;
            var site = frame.Plan.Runtime.Instructions[pc];
            var operation = site.Operation!.Value;
            // Direct CALL uses the same suspended continuation as expression
            // CALL; on completion its value, if any, belongs to the frame stack.
            if (frame.Plan.Body[pc] is FunctionOperations.CALL && operand is not null)
                operation = new(CoreInstructionKind.Push);
            PrimitiveType ResultType(byte opcode, Operand left, Operand right) =>
                ScalarResult(opcode,
                    left is Operand.Value l ? EntityType.Of(l.Content.Type) : throw Invalid("Scalar opcode requires a value."),
                    right is Operand.Value r ? EntityType.Of(r.Content.Type) : throw Invalid("Scalar opcode requires a value."));
            if (site.EnterContract is { } enter && !RuntimeCellOperand.TryEnterBlock(workspace.Stack, enter))
                throw Invalid("Checked BLOCK input conversion failed.");
            if (site.ExitContract is { } exit && !RuntimeCellOperand.TryExitBlock(workspace.Stack, exit))
                throw Invalid("Checked BLOCK result conversion failed.");
            var result = workspace.Execute(operation, pc + 1,
                input: operand is null ? null : () => operand,
                returnsValue: frame.Plan.Runtime.Result is not null,
                normalizeReturn: RuntimeCellOperand.CanonicalizeTyped,
                read: () => evaluator.Load(operand!),
                write: value =>
                {
                    if (operation.Kind == CoreInstructionKind.Initialize)
                        bindings.Initialize(frame.IdAt(operation.Argument), RuntimeCellOperand.CanonicalizeTyped(value));
                    else _ = evaluator.Store(operand!, value);
                },
                truth: predicate => predicate is Operand.Value value
                    ? value.Content.Bits != 0 : throw Invalid("Predicate requires an ordinary value."),
                scalar: (values, opcode) =>
                {
                    var right = values[^1];
                    var left = RuntimeCellOperand.IsUnary(opcode) ? right : values[^2];
                    return RuntimeCellOperand.TryApplyScalar(values, opcode, ResultType(opcode, left, right));
                },
                select: value => site.Selection!.Resolve(RuntimeCellOperand.Bits(value)));
            if (result.Faulted)
                throw Invalid(operation.Kind == CoreInstructionKind.Trap ? "Explicit trap." : "Scalar arithmetic trap.");
            return result;
        }

    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
