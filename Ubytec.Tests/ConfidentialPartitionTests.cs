using System.Security.Cryptography;
using Ubytec.Crypto.Software;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialPartitionTests
{
    [Fact]
    public void IndependentlyProtectedBodiesValidateWithoutOtherEntityKeys()
    {
        const string registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
        const string manifest = """
            {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"z",
             "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
             "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
            """;
        const string source = """
            module (name:"mixed", version:"1", author:"Ubytec")
            {
                public func Main() -> t_int64 {
                    call A
                    return
                }
                private secret func A() -> t_int64 {
                    call B
                    return
                }
                private secret func B() -> t_int64 {
                    push 42
                    return
                }
            }
            """;
        using var device = MlKem768SoftwareKey.Generate();
        using var original = MlKem768SoftwareKey.Generate();
        using var directory = MlKem768SoftwareKey.Generate();
        using var first = MlKem768SoftwareKey.Generate();
        using var second = MlKem768SoftwareKey.Generate();
        var link = ExtensionOpcodeLinker.Link(registry, [manifest]);
        var sender = new MlKem768Encapsulator();
        ConfidentialEntityPolicy Policy(MlKem768SoftwareKey key) =>
            new(ConfidentialProtectionProfile.SoftwareDual, device.Recipient, key.Recipient);
        int authorizations = 0;
        ConfidentialEntityOpenPolicy Open(MlKem768SoftwareKey key) =>
            new(Policy(key), device, key, (_, _) => { authorizations++; return true; });
        var group = ConfidentialMixedModuleCompiler.Compile(source, "vendor", link,
            ConfidentialProtectionProfile.SoftwareDual, device.Recipient, original.Recipient, sender);
        var identities = new Dictionary<string, Guid>();
        var package = ConfidentialEntityPartitioner.Partition(group, group.ExportDigest(), link,
            Open(original), Policy(directory), entry =>
            {
                identities.Add(entry.Name, entry.DeclarationId);
                return Policy(entry.Name == "A" ? first : second);
            }, sender);
        Assert.Equal(new uint[] {1,2}, package.ProtectedSlots.ToArray());
        byte[] pin = package.ExportDigest();
        authorizations = 0;
        ConfidentialEntityPartitioner.ValidateEntity(package, pin, 1, identities["A"], link,
            Open(directory), Open(first));
        Assert.Equal(4, authorizations);
        authorizations = 0;
        Assert.Throws<CryptographicException>(() => ConfidentialEntityPartitioner.ValidateEntity(package,
            pin, 1, identities["B"], link, Open(directory), Open(first)));
        Assert.Equal(2, authorizations);
        Assert.Throws<InvalidDataException>(() => ConfidentialEntityPartitioner.ValidateEntity(package,
            pin, 1, identities["A"], link, Open(directory), Open(second)));
        Assert.Throws<InvalidDataException>(() => ConfidentialEntityPartitioner.Partition(group,
            group.ExportDigest(), link, Open(original), Policy(directory), _ => Policy(first), sender));
    }
}
