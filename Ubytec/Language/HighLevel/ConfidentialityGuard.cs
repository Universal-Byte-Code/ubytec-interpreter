using System.Text.Json;
using System.Security.Cryptography;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel;

/// <summary>Fail closed until confidential packaging and admission are implemented.
/// Guards module-level paths, not arbitrary host inspection of an AST.</summary>
internal static class ConfidentialityGuard
{
    internal static void RequireClearModule(Module module)
    {
        byte[] ast = JsonSerializer.SerializeToUtf8Bytes(module, global::SerializerOptionsHelper.Options);
        try { RequireClearAst(ast); }
        finally { CryptographicOperations.ZeroMemory(ast); }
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
