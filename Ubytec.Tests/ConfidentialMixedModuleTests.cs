using System.Security.Cryptography;
using System.Text;
using Ubytec.Crypto.Software;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialMixedModuleTests
{
    private const string Registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
    private const string Manifest = """
        {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"z",
         "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
         "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
        """;
    private const string Source = """
        module (name:"mixed", version:"1", author:"Ubytec")
        {
            public func Calculate() -> t_int64
            {
                call HiddenCalculation;
                return;
            }
            private secret func HiddenCalculation() -> t_int64
            {
                push 42;
                return;
            }
        }
        """;

    [Fact]
    public void MixedModuleResolvesPrivateSecretCallWithoutPublishingItsBodyOrName()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var link = ExtensionOpcodeLinker.Link(Registry, [Manifest]);
        const ConfidentialProtectionProfile profile = ConfidentialProtectionProfile.SoftwareDual;
        var module = ConfidentialMixedModuleCompiler.Compile(Source, "vendor", link, profile,
            device.Recipient, authority.Recipient, new MlKem768Encapsulator());
        Assert.Equal(2, module.SlotCount);
        Assert.Equal("Calculate", Assert.Single(module.PublicEntries).Interface.Name);
        Assert.Equal(new ConfidentialCallSite(0, 0, 1), Assert.Single(module.BoundaryCalls));
        Assert.False(module.IsProtected(0));
        Assert.True(module.IsProtected(1));
        Assert.Empty(module.ExportClearCode(1));
        Assert.DoesNotContain("HiddenCalculation", Encoding.UTF8.GetString(module.ExportManifest()));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(module.ExportEnvelope()));
        byte[] pin = module.ExportDigest();
        ConfidentialMixedModuleCompiler.Validate(module, pin, link, profile, device.Recipient, authority.Recipient,
            device, authority, (_, _) => true);
        int calls = 0;
        pin[0] ^= 1;
        Assert.Throws<CryptographicException>(() => ConfidentialMixedModuleCompiler.Validate(module, pin,
            link, profile, device.Recipient, authority.Recipient, device, authority,
            (_, _) => { calls++; return true; }));
        Assert.Equal(0, calls);
        byte[] clear = module.ExportClearCode(0);
        clear[0] ^= 1;
        Assert.NotEqual(clear, module.ExportClearCode(0));
    }
}
