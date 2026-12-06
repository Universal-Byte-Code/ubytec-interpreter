using System.Security.Cryptography;
using Ubytec.Crypto.Software;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialSourceCompilerTests
{
    private const string Registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
    private const string Manifest = """
        {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"z",
         "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
         "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
        """;
    private const string Source = """
        module (name:"secret-test", version:"1", author:"Ubytec")
        {
            public secret func Hidden() -> t_int64
            {
                push 42;
                return;
            }
        }
        """;
    private const ConfidentialProtectionProfile Profile = ConfidentialProtectionProfile.SoftwareDual;
    private static ExtensionOpcodeLink Link() => ExtensionOpcodeLinker.Link(Registry, [Manifest]);

    [Fact]
    public void SourceCompilesToAuthenticatedPublicInterfaceAndProtectedObject()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var link = Link();
        var sender = new MlKem768Encapsulator();
        var item = Assert.Single(ConfidentialSourceCompiler.Compile(Source, "vendor", link, Profile,
            device.Recipient, authority.Recipient, sender));
        Assert.Equal("Hidden", item.Interface.Name);
        Assert.Equal(PrimitiveType.Int64, item.Interface.ReturnType);
        Assert.Empty(item.Interface.Arguments);
        ConfidentialSourceCompiler.Validate(item.Interface, item.Envelope, SHA256.HashData(item.Envelope),
            link, Profile, device.Recipient, authority.Recipient, device, authority, (_, _) => true);
        var changed = Assert.Single(ConfidentialSourceCompiler.Compile(Source.Replace("42", "43"), "vendor",
            link, Profile, device.Recipient, authority.Recipient, sender));
        Assert.Equal(item.Interface.ExportCanonical(), changed.Interface.ExportCanonical());
        Assert.NotEqual(item.Envelope, changed.Envelope);
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(item.Envelope));
        var wrong = new ConfidentialCallableInterface("vendor", item.Interface.Module, item.Interface.Version,
            item.Interface.DeclarationId, "Hidden", ConfidentialCallableKind.Function, PrimitiveType.UInt64, []);
        int calls = 0;
        Assert.Throws<InvalidDataException>(() => ConfidentialSourceCompiler.Validate(wrong, item.Envelope,
            SHA256.HashData(item.Envelope), link, Profile, device.Recipient, authority.Recipient,
            device, authority, (_, _) => { calls++; return true; }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void UnsupportedVisibilityAndClearCallablesFailClosed()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var sender = new MlKem768Encapsulator();
        foreach (string modifiers in new[] {"private secret", "public", "secret"})
            Assert.Throws<NotSupportedException>(() => ConfidentialSourceCompiler.Compile(
                Source.Replace("public secret", modifiers), "vendor", Link(), Profile,
                device.Recipient, authority.Recipient, sender));
    }
}
