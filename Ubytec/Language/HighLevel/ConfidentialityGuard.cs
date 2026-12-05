using System.Text.Json;
using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Operations.CoreOperations;
using System.Security.Cryptography;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel;

/// <summary>Fail closed until confidential packaging and admission are implemented.
/// Guards module-level paths, not arbitrary host inspection of an AST.</summary>
internal static class ConfidentialityGuard
{
    internal static void RequireClearModule(Module module)
    {
        VisitDeclaration(module);
    }

    private static void RequireClear(TypeModifiers flags)
    {
        if ((flags & TypeModifiers.Secret) != 0)
            throw new InvalidDataException("Secret content requires confidential packaging; clear compilation is forbidden.");
    }

    private static void Members<T>(IEnumerable<T> members) where T : IUbytecHighLevelEntity
    {
        foreach (var member in members) VisitDeclaration(member);
    }

    private static void Locals(LocalContext? context)
    {
        if (context is not { } value) return;
        Members(value.Variables);
        Members(value.Functions);
        Members(value.Actions);
    }

    private static void Globals(GlobalContext? context)
    {
        if (context is not { } value) return;
        Members(value.Fields);
        Members(value.Properties);
        Members(value.Functions);
        Members(value.Actions);
    }

    private static void Body(SyntaxSentence? body)
    {
        if (body is null) return;
        var pending = new Stack<SyntaxSentence>();
        pending.Push(body);
        while (pending.Count != 0)
        {
            var sentence = pending.Pop();
            foreach (var node in sentence.Nodes)
            {
                if (node.Entity is VAR variable) RequireClear(variable.Variable.Type.Modifiers);
                if (node.Entity is IBlockOpCode block && block.BlockType is { } type)
                    RequireClear(type.Modifiers);
                if (node.Entity is BLOCK contracted && contracted.InputTypes is { } inputs)
                    foreach (var input in inputs) RequireClear(input.Modifiers);
            }
            foreach (var child in sentence.Sentences) pending.Push(child);
        }
    }

    private static void VisitDeclaration(IUbytecHighLevelEntity entity)
    {
        if (entity is IUbytecContextEntity context) RequireClear(context.Modifiers);
        switch (entity)
        {
            case Module m:
                Members(m.Fields); Members(m.Properties); Members(m.Functions); Members(m.Actions);
                Members(m.Interfaces); Members(m.Classes); Members(m.Structs); Members(m.Records);
                Members(m.Enums); Members(m.SubModules); Locals(m.LocalContext); Globals(m.GlobalContext);
                break;
            case Class c:
                Members(c.Fields); Members(c.Properties); Members(c.Functions); Members(c.Actions);
                Members(c.Interfaces); Members(c.Classes); Members(c.Structs); Members(c.Records);
                Members(c.Enums); Locals(c.Locals); Globals(c.Globals);
                break;
            case Struct s:
                Members(s.Fields); Members(s.Properties); Members(s.Functions); Members(s.Actions);
                Locals(s.Locals); Globals(s.Globals);
                break;
            case Record r:
                Members(r.Properties); Members(r.Functions); Members(r.Actions);
                Locals(r.Locals); Globals(r.Globals);
                break;
            case Interface i:
                Members(i.Properties); Members(i.Functions); Members(i.Actions);
                break;
            case Func f:
                RequireClear(f.ReturnType.Modifiers); Members(f.Arguments); Locals(f.Locals); Body(f.Definition);
                break;
            case Action act:
                Members(act.Arguments); Locals(act.Locals); Body(act.Definition);
                break;
            case Field field: RequireClear(field.Type.Modifiers); break;
            case Argument argument: RequireClear(argument.Modifiers | argument.Type.Modifiers); break;
            case Variable variable: RequireClear(variable.Modifiers | variable.Type.Modifiers); break;
            case Property property:
                RequireClear(property.Type.Modifiers);
                Members(property.AccessorContext.ToArray());
                break;
        }
    }

    internal static void RequireClearAst(ReadOnlySpan<byte> ast)
    {
        byte[] bytes = ast.ToArray();
        try
        {
            using var document = JsonDocument.Parse(bytes);
            Visit(document.RootElement);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void Visit(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("Modifiers") || property.NameEquals("modifiers"))
                {
                    if (property.Value.ValueKind == JsonValueKind.Number &&
                        property.Value.TryGetInt32(out int flags) && (flags & (int)TypeModifiers.Secret) != 0 ||
                        property.Value.ValueKind == JsonValueKind.String &&
                        System.Enum.TryParse<TypeModifiers>(property.Value.GetString(), true, out var named) &&
                        (named & TypeModifiers.Secret) != 0)
                        throw new InvalidDataException("Secret content requires confidential packaging; clear compilation is forbidden.");
                }
                Visit(property.Value);
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) Visit(item);
    }
}
