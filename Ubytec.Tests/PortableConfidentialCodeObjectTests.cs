using System.Security.Cryptography;
using Ubytec.Crypto.Software;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableConfidentialCodeObjectTests
{
    private const string Registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
    private static string Manifest(string name) => $$"""
        {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"{{name}}",
         "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
         "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
        """;
    private static ExtensionOpcodeLink Source() => ExtensionOpcodeLinker.Link(Registry, [Manifest("z")]);
    private static ExtensionOpcodeLink Target() => ExtensionOpcodeLinker.Link(Registry,
        Enumerable.Range(0, 15).Select(i => Manifest($"a{i:D2}")).Append(Manifest("z")));
    private static ConfidentialCodeIdentity Identity(string module = "module", string contract = "interface") =>
        new("vendor", module, "1", Guid.Parse("12345678-1234-8234-9234-123456789abc"),
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(contract)), SHA256.HashData("tables"u8));
    private const ConfidentialProtectionProfile Profile = ConfidentialProtectionProfile.SoftwareDual;

    [Fact]
    public void RealKemObjectRebindPreservesSemanticIdentityAndChangesEffectiveAddress()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var sender = new MlKem768Encapsulator();
        var source = Source(); var target = Target(); var identity = Identity();
        var entry = source.Resolve("z", "ADD");
        byte[] image = PortableConfidentialCodeObject.Seal(
            [[new EffectiveRelocatableInstruction(entry.Effective, [7])]],
            identity, source, Profile, device.Recipient, authority.Recipient, sender);
        byte[] pin = SHA256.HashData(image);
        PortableConfidentialCodeObject.Validate(image, pin, identity, source, Profile,
            device.Recipient, authority.Recipient, device, authority, (_, _) => true);
        int calls = 0;
        Assert.Throws<InvalidDataException>(() => PortableConfidentialCodeObject.Validate(image, pin,
            Identity("other"), source, Profile, device.Recipient, authority.Recipient, device, authority,
            (_, _) => { calls++; return true; }));
        Assert.Throws<InvalidDataException>(() => PortableConfidentialCodeObject.Validate(image, pin,
            Identity(contract: "other"), source, Profile, device.Recipient, authority.Recipient, device, authority,
            (_, _) => { calls++; return true; }));
        Assert.Equal(0, calls);
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialCodeObject.Rebind(image, pin,
            identity, source, target, Profile, device.Recipient, authority.Recipient, device, authority,
            (_, _) => { calls++; return true; }, (_, _, _) => false, sender));
        Assert.Equal(0, calls);
        byte[] changed = PortableConfidentialCodeObject.Rebind(image, pin, identity, source, target,
            Profile, device.Recipient, authority.Recipient, device, authority, (_, _) => true,
            (artifact, from, to) => artifact == Convert.ToHexString(pin) && from != to, sender);
        PortableConfidentialCodeObject.Validate(changed, SHA256.HashData(changed), identity, target, Profile,
            device.Recipient, authority.Recipient, device, authority, (_, _) => true);
        Assert.Throws<InvalidDataException>(() => PortableConfidentialCodeObject.Validate(changed,
            SHA256.HashData(changed), identity, source, Profile, device.Recipient, authority.Recipient,
            device, authority, (_, _) => true));
        var context = PortableConfidentialCodeObject.Context(identity, target, Profile, device.Recipient, authority.Recipient);
        byte[] plaintext = PortableConfidentialProtection.Open(changed, SHA256.HashData(changed), context,
            device, authority, (_, _) => true);
        try
        {
            var op = Assert.IsType<EffectiveRelocatableInstruction>(Assert.Single(Assert.Single(PortableCodeObject.Decode(plaintext, target))));
            Assert.Equal(target.Resolve("z", "ADD").Effective, op.Effective);
            Assert.Equal(new byte[] { 7 }, op.Operands.ToArray());
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(changed));
    }

    [Fact]
    public void RebindCannotChangeManifestOrAbsoluteAddress()
    {
        var source = Source(); var entry = source.Resolve("z", "ADD");
        byte[] local = PortableCodeObject.Encode([[new LocalRelocatableInstruction(entry.Package, entry.Local, [])]], source);
        byte[] absolute = PortableCodeObject.Encode([[new EffectiveRelocatableInstruction(entry.Effective, [], true)]], source);
        var changed = ExtensionOpcodeLinker.Link(Registry, [Manifest("z") + "\n"]);
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Rebind(local, source, changed));
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Rebind(absolute, source, Target()));
        var rebound = PortableCodeObject.Rebind(local, source, Target());
        Assert.IsType<LocalRelocatableInstruction>(Assert.Single(Assert.Single(PortableCodeObject.Decode(rebound, Target()))));
    }

    [Fact]
    public void AuthenticatedOpaqueBytesAreNotAutomaticallyCodeObjects()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var identity = Identity(); var link = Source();
        var context = PortableConfidentialCodeObject.Context(identity, link, Profile, device.Recipient, authority.Recipient);
        byte[] image = PortableConfidentialProtection.Seal("not a UBCO"u8, context, new MlKem768Encapsulator());
        Assert.Throws<InvalidDataException>(() => PortableConfidentialCodeObject.Validate(image, SHA256.HashData(image),
            identity, link, Profile, device.Recipient, authority.Recipient, device, authority, (_, _) => true));
    }
}
