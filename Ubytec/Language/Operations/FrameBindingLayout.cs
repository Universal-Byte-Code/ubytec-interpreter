using Ubytec.Language.Exceptions;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>Source binding ownership and order, independent of native addresses
/// and portable indices. Body VARs are frame-owned but initialize at execution.</summary>
internal static class FrameBindingLayout
{
    internal enum Origin { Argument, ContextVariable, BodyVariable }

    internal sealed record Binding(string Name, UType Type, Origin DeclaredBy, object? InitialValue)
    {
        internal bool IsLocal => DeclaredBy != Origin.Argument;
        internal bool ReadOnly => (Type.Modifiers & DeclarationModifiers.Mutability) != 0;
    }

    internal static Binding[] Collect(Argument[] arguments, LocalContext? locals, SyntaxSentence definition)
    {
        var result = new List<Binding>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(string name, UType type, TypeModifiers modifiers, Origin origin, object? value)
        {
            var effective = new UType(type.Type, type.Modifiers | (modifiers & DeclarationModifiers.Mutability),
                type.ID, type.Type == PrimitiveType.CustomType ? type.Name : null, checked((nuint)type.FixedArraySize), type.DesignationDepth, type.DesignationDomains);
            if (!names.Add(name))
                throw new SyntaxException(0xBAD06F, $"Duplicate frame symbol '{name}'.");
            result.Add(new Binding(name, effective, origin, value));
        }
        foreach (var argument in arguments)
            Add(argument.Name, argument.Type, argument.Modifiers, Origin.Argument, null);
        foreach (var variable in locals?.Variables ?? [])
            Add(variable.Name, variable.Type, variable.Modifiers, Origin.ContextVariable, variable.Value);
        foreach (var declaration in FunctionEmitter.Instructions(definition).OfType<VAR>())
            Add(declaration.Variable.Name, declaration.Variable.Type, TypeModifiers.None, Origin.BodyVariable, declaration.Variable.Value);
        return [.. result];
    }
}
