using System.Security.Cryptography;
using Ubytec.Crypto.Software;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialInvocationTests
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
                call HiddenCalculation
                return
            }
            private secret func HiddenCalculation() -> t_int64
            {
                push 42
                return
            }
        }
        """;
    [Fact]
    public void InvocationRequiresExactSiteGrantAndCannotBeReplayedOrTransferred()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var link = ExtensionOpcodeLinker.Link(Registry, [Manifest]);
        const ConfidentialProtectionProfile profile = ConfidentialProtectionProfile.SoftwareDual;
        var module = ConfidentialMixedModuleCompiler.Compile(Source, "vendor", link, profile,
            device.Recipient, authority.Recipient, new MlKem768Encapsulator());
        int opens = 0;
        ConfidentialInvocationSupervisor Supervisor() => new(module, module.ExportDigest(), link, profile,
            device.Recipient, authority.Recipient, device, authority, (_, _) => { opens++; return true; });
        var host = Supervisor();
        var foreign = Supervisor();
        var site = Assert.Single(module.BoundaryCalls);
        Assert.Throws<CryptographicException>(() => host.Issue(1, []));
        Assert.Throws<CryptographicException>(() => host.Issue(0, [site with { InstructionOrdinal = 99 }]));
        Assert.Equal(0, opens);
        var denied = host.Issue(0, []);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, host.Invoke(denied).Status);
        Assert.Throws<CryptographicException>(() => host.Invoke(denied));
        var granted = host.Issue(0, [site]);
        Assert.Throws<CryptographicException>(() => foreign.Invoke(granted));
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42), host.Invoke(granted));
        Assert.Throws<CryptographicException>(() => host.Invoke(granted));
        Assert.Equal(4, opens);
    }
}
