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
    public void PrivateOriginCallRequiresExactSemanticGrant()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var link = ExtensionOpcodeLinker.Link(Registry, [Manifest]);
        const ConfidentialProtectionProfile profile = ConfidentialProtectionProfile.SoftwareDual;
        string source = Source.Replace("push 42", "call Leaf").Replace(
            "    private secret func HiddenCalculation", "    private secret func Leaf() -> t_int64 {\n push 42;\n return;\n }\n    private secret func HiddenCalculation");
        var declarations = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations(source);
        Guid caller = declarations.Functions.Single(x => x.Name == "HiddenCalculation").ID;
        Guid target = declarations.Functions.Single(x => x.Name == "Leaf").ID;
        var module = ConfidentialMixedModuleCompiler.Compile(source, "vendor", link, profile,
            device.Recipient, authority.Recipient, new MlKem768Encapsulator());
        Assert.Single(module.PublicEntries);
        var site = Assert.Single(module.BoundaryCalls);
        var host = new ConfidentialInvocationSupervisor(module, module.ExportDigest(), link, profile,
            device.Recipient, authority.Recipient, device, authority, (_, _) => true);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, host.Invoke(host.Issue(0, [site])).Status);
        var grant = new ConfidentialProtectedCallGrant(caller, 0, target);
        Assert.Throws<CryptographicException>(() => host.Invoke(host.Issue(0, [site],
            protectedGrants: [grant with { InstructionOrdinal = 99 }])));
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            host.Invoke(host.Issue(0, [site], protectedGrants: [grant])));
        Assert.DoesNotContain("HiddenCalculation", System.Text.Encoding.UTF8.GetString(module.ExportManifest()));
        Assert.DoesNotContain("Leaf", System.Text.Encoding.UTF8.GetString(module.ExportManifest()));
    }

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
