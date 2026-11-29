using System.Text;
using Ubytec.Language.AST;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Exceptions;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>Internal stack ABI: argument cells on stack, result in RAX, callee restores RBP/RSP.</summary>
internal static class FunctionEmitter
{
    internal static CallableBinding Binding(Func function) =>
        new(function.Name, FunctionCode.Label("func", function.Name, function.ID, "start"), function.Arguments.Length, function.ReturnType);
    internal static CallableBinding Binding(Ubytec.Language.HighLevel.Action action) =>
        new(action.Name, FunctionCode.Label("action", action.Name, action.ID, "start"), action.Arguments.Length, new UType(PrimitiveType.Void));

    internal static IEnumerable<IOpCode> Instructions(SyntaxSentence sentence)
    {
        IEnumerable<IOpCode> Visit(SyntaxNode node)
        {
            if (node.Entity is IOpCode op) yield return op;
            foreach (var child in node.Children ?? [])
                foreach (var opCode in Visit(child)) yield return opCode;
        }
        foreach (var node in sentence.Nodes.Reverse())
            foreach (var op in Visit(node)) yield return op;
        foreach (var child in sentence.Sentences)
            foreach (var op in Instructions(child)) yield return op;
    }

    /// <summary>
    /// Validates one callable and its nested callables without emitting native code.
    /// The checks are shared with the legacy emitter so semantic and native paths cannot drift.
    /// </summary>
    internal static void Validate(string name, Guid id, string kind, Argument[] arguments, LocalContext? locals,
        SyntaxSentence? definition, UType returnType, CompilationScopes scopes)
    {
        ScopeContext frame = CreateFrame(name, id, kind, arguments, locals, definition, returnType);
        int originalCount = scopes.Count;
        scopes.Push(frame);
        try
        {
            ValidateCurrentBody(definition!, locals, returnType, scopes);
            foreach (var nested in locals?.Functions ?? [])
                Validate(nested.Name, nested.ID, "func", nested.Arguments, nested.Locals, nested.Definition, nested.ReturnType, scopes);
            foreach (var nested in locals?.Actions ?? [])
                Validate(nested.Name, nested.ID, "action", nested.Arguments, nested.Locals, nested.Definition, new UType(PrimitiveType.Void), scopes);
        }
        finally
        {
            while (scopes.Count > originalCount) scopes.Pop();
        }
    }

    internal static string Compile(string name, Guid id, string kind, Argument[] arguments, LocalContext? locals,
        SyntaxSentence? definition, UType returnType, CompilationScopes scopes)
    {
        ScopeContext frame = CreateFrame(name, id, kind, arguments, locals, definition, returnType);
        int originalCount = scopes.Count;
        scopes.Push(frame);
        try
        {
            ValidateCurrentBody(definition!, locals, returnType, scopes);
            // Existing optimizers do not model checked block boundaries or their input floors.
            bool contracted = Instructions(definition!).Any(op => op is BLOCK { InputTypes: not null } ||
                op is StackOperations.PUSH { Expression: not null } or StackOperations.POP { Expression: not null }
                    or RETURN { Expression: not null } or VAR { Expression: not null }
                    or FunctionOperations.CALL { ArgumentExpressions: not null } or SWITCH { Expression: not null } ||
                op is IF { Condition: { } ifCondition } && Rich(ifCondition.Syntaxes) ||
                op is WHILE { Condition: { } whileCondition } && Rich(whileCondition.Syntaxes));
            static bool Rich(IEnumerable<Ubytec.Language.Syntax.Interfaces.IUbytecExpressionFragment> fragments) =>
                fragments.Any(f => f is Ubytec.Language.Syntax.ExpressionFragments.ScalarExpressionFragment ||
                    f is Ubytec.Language.Syntax.ExpressionFragments.DisjunctionExpressionFragment d &&
                    d.Alternatives.Any(Rich));
            var valueIR = !contracted && (scopes.OptimizeLoopReductions || scopes.OptimizeBlockReductions || scopes.OptimizeRecordReductions || scopes.OptimizeLookupReductions || scopes.OptimizeFrameRegisters || scopes.OptimizeEffectRegisters)
                ? Ubytec.Language.Tools.Optimization.FunctionValueIR.Lower(definition!) : null;
            var reduction = valueIR is not null && (scopes.OptimizeLoopReductions || scopes.OptimizeBlockReductions)
                ? Ubytec.Language.Tools.Optimization.ByteReductionPlan.TryCreate(valueIR!, frame, arguments, locals, returnType)
                : null;
            var recordReduction = valueIR is not null && scopes.OptimizeRecordReductions
                ? Ubytec.Language.Tools.Optimization.RecordReductionPlan.TryCreate(valueIR!, frame, arguments, locals, returnType)
                : null;
            var lookupReduction = valueIR is not null && scopes.OptimizeLookupReductions
                ? Ubytec.Language.Tools.Optimization.LookupReductionPlan.TryCreate(valueIR!, frame, arguments, locals, returnType)
                : null;
            bool registers = valueIR is not null && reduction is null && recordReduction is null && lookupReduction is null && (scopes.OptimizeFrameRegisters || scopes.OptimizeEffectRegisters) &&
                Ubytec.Language.Tools.Optimization.FrameRegisterPlan.Apply(
                    valueIR!, frame,
                    new HashSet<string>(arguments.Select(a => a.Name).Concat(
                        (locals?.Variables ?? []).Select(v => v.Name)), StringComparer.Ordinal), scopes.OptimizeEffectRegisters);
            frame.ReloadRegistersAfterEffects = registers && scopes.OptimizeEffectRegisters;
            var output = new StringBuilder();
            output.AppendLine(frame.StartLabel + ":");
            output.AppendLine("push rbp\n  mov rbp, rsp");
            if (frame.FrameSize != 0) output.AppendLine($"sub rsp, {frame.FrameSize}");
            foreach (var local in locals?.Variables ?? [])
            {
                long initial = FunctionCode.InitialValue(local.Type, local.Value);
                output.AppendLine($"mov rax, 0x{unchecked((ulong)initial):X16}\n  mov qword {frame.Symbols[local.Name].Address}, rax");
            }
            if (registers)
            {
                output.AppendLine(frame.ReloadRegistersAfterEffects
                    ? "; effect-registers: write-through copies, raw-store/call reload boundaries"
                    : "; frame-registers: write-through leaf values");
                foreach (var binding in frame.Symbols.Values.Where(b => b.Register is not null))
                    output.AppendLine($"mov {binding.Register}, qword {binding.Address}");
            }
            // Compile the reference body even when replacing it: native scope/control validation and
            // return tracking must continue to run with exactly the original backend rules.
            string body = ASTCompiler.CompileAST(new SyntaxTree(definition!), scopes);
            output.Append(lookupReduction is not null ? lookupReduction.Emit(frame) : recordReduction is not null ? recordReduction.Emit(frame) : reduction is null ? body : scopes.OptimizeBlockReductions
                ? Ubytec.Language.Tools.Optimization.BlockByteReductionPlan.Emit(reduction, frame, scopes.UseAvx2BlockReductions)
                : reduction.Emit(frame));
            if (scopes.Count != originalCount + 1)
                throw new SyntaxException(0xBAD070, $"Unbalanced block scopes in '{name}'.");
            if (returnType.Type == PrimitiveType.Void) output.AppendLine("xor eax, eax");
            output.AppendLine(frame.EndLabel + ":\n  mov rsp, rbp\n  pop rbp\n  ret");
            // Nested definitions sit after RET; executing the parent cannot fall into them.
            foreach (var nested in locals?.Functions ?? []) output.AppendLine(nested.Compile(scopes));
            foreach (var nested in locals?.Actions ?? []) output.AppendLine(nested.Compile(scopes));
            return output.ToString();
        }
        finally
        {
            while (scopes.Count > originalCount) scopes.Pop();
        }
    }

    private static ScopeContext CreateFrame(
        string name,
        Guid id,
        string kind,
        Argument[] arguments,
        LocalContext? locals,
        SyntaxSentence? definition,
        UType returnType)
    {
        if (definition is null) throw new SyntaxException(0xBAD06B, $"'{name}' has no executable body.");
        if (returnType.Type != PrimitiveType.Void && !FunctionCode.IsCellType(returnType))
            throw new SyntaxException(0xBAD06C, $"Return type {returnType} is not supported by the cell ABI.");

        var frame = new ScopeContext
        {
            StartLabel = FunctionCode.Label(kind, name, id, "start"),
            EndLabel = FunctionCode.Label(kind, name, id, "end"),
            DeclaredByKeyword = kind,
            ExpectedReturnType = returnType,
            ArgumentCount = arguments.Length
        };
        frame.Callables.Add(name, new(name, frame.StartLabel, arguments.Length, returnType));

        void Add(StackBinding binding)
        {
            if (!FunctionCode.IsCellType(binding.Type))
                throw new SyntaxException(0xBAD06E, $"Unsupported frame type for '{binding.Name}': {binding.Type}.");
            if (!frame.Symbols.TryAdd(binding.Name, binding))
                throw new SyntaxException(0xBAD06F, $"Duplicate frame symbol '{binding.Name}'.");
        }

        var storage = new ActivationStorageLayout();
        int argumentIndex = 0;
        foreach (var binding in FrameBindingLayout.Collect(arguments, locals, definition))
        {
            Add(binding.IsLocal
                ? storage.ReserveBinding(binding.Name, binding.Type, binding.ReadOnly)
                : new(binding.Name, binding.Type,
                    ActivationStorageLayout.ArgumentOffset(arguments.Length, argumentIndex++), binding.ReadOnly));
        }
        foreach (var selection in Instructions(definition).OfType<SWITCH>())
            frame.SwitchSlots.Enqueue(storage.ReserveCell());
        frame.FrameSize = storage.FrameSize;

        foreach (var nested in locals?.Functions ?? []) frame.Callables.Add(nested.Name, Binding(nested));
        foreach (var nested in locals?.Actions ?? []) frame.Callables.Add(nested.Name, Binding(nested));
        return frame;
    }

    private static void ValidateCurrentBody(
        SyntaxSentence definition,
        LocalContext? locals,
        UType returnType,
        CompilationScopes scopes)
    {
        if (Instructions(definition).Any(op =>
            op is MemoryOperations.LOAD { TargetExpression: not null } or
                  MemoryOperations.STORE { TargetExpression: not null }))
            throw new SyntaxException(0xBAD066, "Computed memory operands require a reference-capable execution profile.");
        FunctionStackValidator.Validate(definition, scopes, returnType);

        foreach (var local in locals?.Variables ?? [])
            _ = FunctionCode.InitialValue(local.Type, local.Value);

        foreach (IOpCode operation in Instructions(definition))
        {
            // Validate scalar lowering (including names, mutations and types) on
            // the semantic-only path as well as the native and indexed paths.
            void Check(ScalarExpressionFragment scalar, UType? type = null) =>
                ScalarExpressions.EmitValue(scalar, type, name => FunctionCode.BindingCellType(scopes.ResolveSymbol(name)),
                    _ => {}, name => { _ = scopes.ResolveSymbol(name); },
                    name =>
                    {
                        var binding = scopes.ResolveSymbol(name);
                        if (binding.ReadOnly)
                            throw new SyntaxException(0xBAD064, $"Cannot store to readonly symbol '{name}'.");
                    }, _ => {}, resolveCall: name =>
                    {
                        var target = scopes.ResolveCallable(name);
                        return (target.ArgumentCount, target.ReturnType);
                    }, call: _ => {});
            void CheckFragments(IEnumerable<Ubytec.Language.Syntax.Interfaces.IUbytecExpressionFragment> fragments, UType? type)
            {
                foreach (var fragment in fragments)
                    if (fragment is ScalarExpressionFragment scalar) Check(scalar, type);
                    else if (fragment is DisjunctionExpressionFragment disjunction)
                        foreach (var alternative in disjunction.Alternatives) CheckFragments(alternative, type);
            }
            if (operation is StackOperations.PUSH { Expression: { } pushed }) Check(pushed);
            if (operation is StackOperations.POP { Expression: { } discarded }) Check(discarded);
            if (operation is RETURN { Expression: { } returned }) Check(returned);
            if (operation is SWITCH { Expression: { } selector }) Check(selector);
            if (operation is FunctionOperations.CALL { ArgumentExpressions: { } arguments })
                foreach (var argument in arguments) Check(argument);
            if (operation is VAR { Expression: { } initialized } variable)
            {
                if (scopes.ResolveSymbol(variable.Variable.Name).ReadOnly)
                    throw new SyntaxException(0xBAD064, "Dynamic initialization of readonly bindings is not supported.");
                Check(initialized);
            }
            if (operation is IF { Condition: { } conditional } branch) CheckFragments(conditional.Syntaxes, branch.BlockType);
            if (operation is WHILE { Condition: { } loopCondition } loop) CheckFragments(loopCondition.Syntaxes, loop.BlockType);
            switch (operation)
            {
                case VAR declaration:
                    _ = FunctionCode.InitialValue(declaration.Variable.Type, declaration.Variable.Value);
                    break;

                case RETURN { BlockType: UType actual }:
                    if (actual.Type != returnType.Type || actual.Modifiers != returnType.Modifiers)
                        throw new SyntaxException(0xBAD073, $"RETURN type {actual} differs from function type {returnType}.");
                    break;

                case MemoryOperations.LOAD { VariableName: { } name }:
                    _ = scopes.ResolveSymbol(name);
                    break;

                case MemoryOperations.STORE { VariableName: { } name }:
                {
                    StackBinding binding = scopes.ResolveSymbol(name);
                    if (binding.ReadOnly)
                        throw new SyntaxException(0xBAD064, $"Cannot store to readonly symbol '{binding.Name}'.");
                    break;
                }
            }
        }
    }
}
