using System.Security.Cryptography;
using Ubytec.Crypto.Software;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialPartitionTests
{
    private sealed class TestAuthorityStore(ConfidentialAuthorityCheckpoint current) : IConfidentialAuthorityStore
    {
        public ConfidentialAuthorityCheckpoint Current { get; set; } = current;
        public ConfidentialAuthorityCheckpoint ReadCurrent() => Current;
    }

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
        byte[] packagePin = package.ExportDigest();
        byte[] wire = ConfidentialPartitionCodec.Encode(package);
        var decoded = ConfidentialPartitionCodec.Decode(wire, packagePin);
        Assert.Equal(packagePin, decoded.ExportDigest());
        Assert.Equal(wire, ConfidentialPartitionCodec.Encode(decoded));
        Assert.Equal(package.ExportDirectory(), decoded.ExportDirectory());
        Assert.Equal(package.ExportEntity(1), decoded.ExportEntity(1));
        Assert.Equal(package.ExportEntity(2), decoded.ExportEntity(2));
        Assert.Throws<InvalidDataException>(() => ConfidentialPartitionCodec.Decode(wire[..^1], packagePin));
        Assert.Throws<InvalidDataException>(() => ConfidentialPartitionCodec.Decode([.. wire, 0], packagePin));
        Assert.Throws<CryptographicException>(() => ConfidentialPartitionCodec.Decode(wire, new byte[32]));
        byte[] changed = wire.ToArray(); changed[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => ConfidentialPartitionCodec.Decode(changed, packagePin));
        byte[] version = wire.ToArray(); version[4] = 1;
        Assert.Throws<InvalidDataException>(() => ConfidentialPartitionCodec.Decode(version, packagePin));
        byte[] length = wire.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(length.AsSpan(40), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => ConfidentialPartitionCodec.Decode(length, packagePin));
        // Construct all subsequent supervisors using the independently decoded package.
        package = decoded;
        var main = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations(source)
            .Functions.Single(x => x.Name == "Main").ID;
        var firstGrant = new ConfidentialProtectedCallGrant(main, 0, identities["A"]);
        var secondGrant = new ConfidentialProtectedCallGrant(identities["A"], 0, identities["B"]);
        int beforeDirect = authorizations;
        var direct = ConfidentialEntityPartitioner.Compile(source, "vendor", link, Policy(directory),
            entry =>
            {
                Assert.Equal(identities[entry.Name], entry.DeclarationId);
                return Policy(entry.Name == "A" ? first : second);
            }, sender);
        Assert.Equal(beforeDirect, authorizations);
        Assert.Equal(package.ExportManifest(), direct.ExportManifest());
        Assert.NotEqual(package.ExportSourcePin(), direct.ExportSourcePin());
        Assert.Equal(package.ProtectedSlots, direct.ProtectedSlots);
        direct = ConfidentialPartitionCodec.Decode(ConfidentialPartitionCodec.Encode(direct), direct.ExportDigest());
        var directSupervisor = new ConfidentialPartitionSupervisor(direct, direct.ExportDigest(), link,
            Open(directory), id => Open(id == identities["A"] ? first : second));
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            directSupervisor.InvokeLazy(directSupervisor.Issue(main, [firstGrant, secondGrant])));
        Assert.Throws<InvalidDataException>(() => ConfidentialEntityPartitioner.Compile(source, "vendor", link,
            Policy(directory), _ => Policy(first), sender));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            ConfidentialEntityOpenPolicy Guarded(MlKem768SoftwareKey key) =>
                Open(key) with { PlaintextMemory = ConfidentialPlaintextMemory.Guarded };
            var guardedSupervisor = new ConfidentialPartitionSupervisor(direct, direct.ExportDigest(), link,
                Guarded(directory), id => Guarded(id == identities["A"] ? first : second));
            Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
                guardedSupervisor.InvokeLazy(guardedSupervisor.Issue(main, [firstGrant, secondGrant])));
            Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
                guardedSupervisor.Invoke(guardedSupervisor.Issue(main, [firstGrant, secondGrant])));
            var guardedBatch = guardedSupervisor.RecordBatchLazy([
                guardedSupervisor.Issue(main, [firstGrant, secondGrant]),
                guardedSupervisor.Issue(main, [firstGrant, secondGrant])], parallel: true);
            Assert.All(guardedBatch.Results, result =>
                Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42), result));
            Assert.Equal(guardedBatch.Results.ToArray(), directSupervisor.ReplayBatchLazy([
                directSupervisor.Issue(main, [firstGrant, secondGrant]),
                directSupervisor.Issue(main, [firstGrant, secondGrant])], guardedBatch.Receipt,
                parallel: false).ToArray());

            var argumentSource = source.Replace("call B", "push 19\npush 23\ncall B", StringComparison.Ordinal)
                .Replace("func B()", "func B(t_int64 x, t_int64 y)", StringComparison.Ordinal)
                .Replace("push 42", "load x\nload y\nadd", StringComparison.Ordinal);
            var argumentIds = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations(argumentSource)
                .Functions.ToDictionary(x => x.Name, x => x.ID);
            var argumentPackage = ConfidentialEntityPartitioner.Compile(argumentSource, "vendor", link, Policy(directory),
                entry => Policy(entry.Name == "A" ? first : second), sender);
            var argumentSupervisor = new ConfidentialPartitionSupervisor(argumentPackage, argumentPackage.ExportDigest(), link,
                Guarded(directory), id => Guarded(id == argumentIds["A"] ? first : second));
            ConfidentialProtectedCallGrant[] argumentGrants = [new(argumentIds["Main"], 0, argumentIds["A"]),
                new(argumentIds["A"], 2, argumentIds["B"])];
            var argumentBatch = argumentSupervisor.RecordBatchLazy([
                argumentSupervisor.Issue(argumentIds["Main"], argumentGrants),
                argumentSupervisor.Issue(argumentIds["Main"], argumentGrants)], parallel: true);
            Assert.All(argumentBatch.Results, result =>
                Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42), result));
            var managedArguments = new ConfidentialPartitionSupervisor(argumentPackage, argumentPackage.ExportDigest(), link,
                Open(directory), id => Open(id == argumentIds["A"] ? first : second));
            Assert.Equal(argumentBatch.Results.ToArray(), managedArguments.ReplayBatchLazy([
                managedArguments.Issue(argumentIds["Main"], argumentGrants),
                managedArguments.Issue(argumentIds["Main"], argumentGrants)], argumentBatch.Receipt,
                parallel: false).ToArray());

            const string guardedBody = """
                t_int64 hidden 2
                load hidden
                switch
                branch 1
                    push 7
                end
                branch 2
                    push 42
                end
                default
                    push 9
                end
                return
                """;
            var literalSource = source.Replace("push 42", guardedBody[..guardedBody.LastIndexOf("return", StringComparison.Ordinal)],
                StringComparison.Ordinal);
            var literalPackage = ConfidentialEntityPartitioner.Compile(literalSource, "vendor", link, Policy(directory),
                entry => Policy(entry.Name == "A" ? first : second), sender);
            var literalSupervisor = new ConfidentialPartitionSupervisor(literalPackage, literalPackage.ExportDigest(), link,
                Guarded(directory), id => Guarded(id == identities["A"] ? first : second));
            Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
                literalSupervisor.InvokeLazy(literalSupervisor.Issue(main, [firstGrant, secondGrant])));
            var literalBatch = literalSupervisor.RecordBatchLazy([
                literalSupervisor.Issue(main, [firstGrant, secondGrant]),
                literalSupervisor.Issue(main, [firstGrant, secondGrant])], parallel: true);
            Assert.All(literalBatch.Results, result =>
                Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42), result));
            var managedLiteral = new ConfidentialPartitionSupervisor(literalPackage, literalPackage.ExportDigest(), link,
                Open(directory), id => Open(id == identities["A"] ? first : second));
            Assert.Equal(literalBatch.Results.ToArray(), managedLiteral.ReplayBatchLazy([
                managedLiteral.Issue(main, [firstGrant, secondGrant]),
                managedLiteral.Issue(main, [firstGrant, secondGrant])], literalBatch.Receipt,
                parallel: false).ToArray());
        }
        var localSource = source.Replace("push 42", "t_int64 hidden 42\n                    load hidden", StringComparison.Ordinal);
        var withLocal = ConfidentialEntityPartitioner.Compile(localSource, "vendor", link, Policy(directory),
            entry => Policy(entry.Name == "A" ? first : second), sender);
        // Inspect only the directory through the trusted internal verification path.
        ConfidentialEntityPartitioner.WithSelectedImage(withLocal, withLocal.ExportDigest(), link, Open(directory),
            _ => Array.Empty<ConfidentialEntitySelection>(), (image, catalog, _, revision, directoryDigest) =>
            {
                Assert.Equal(1u, revision);
                var template = PortableBinaryCodec.Decode(image).Executable!;
                Assert.Empty(template.Functions[2].LocalTypeIndices);
                Assert.Empty(template.Strings);
                Assert.Empty(template.Constants);
                byte[] restored = ConfidentialEntityPartitioner.OpenResidentImage(withLocal, image, 2, link,
                    Open(second), revision, directoryDigest);
                try
                {
                    var actual = PortableBinaryCodec.Decode(restored).Executable!;
                    Assert.Single(actual.Functions[2].LocalTypeIndices);
                    Assert.Empty(actual.Functions[1].LocalTypeIndices);
                    Assert.Equal(template.Types.ToArray(), actual.Types.ToArray());
                }
                finally { CryptographicOperations.ZeroMemory(restored); }
                return true;
            });
        var localSupervisor = new ConfidentialPartitionSupervisor(withLocal, withLocal.ExportDigest(), link,
            Open(directory), id => Open(id == identities["A"] ? first : second));
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            localSupervisor.InvokeLazy(localSupervisor.Issue(main, [firstGrant, secondGrant])));
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            localSupervisor.Invoke(localSupervisor.Issue(main, [firstGrant, secondGrant])));
        string packageFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ubcp");
        try
        {
            File.WriteAllBytes(packageFile, ConfidentialPartitionCodec.Encode(withLocal));
            var accessed = new List<Guid>();
            using (var disk = ConfidentialPartitionCodec.OpenFile(packageFile, withLocal.ExportDigest()))
            {
                Assert.Equal(withLocal.ExportDigest(), disk.ExportDigest());
                Assert.Equal(withLocal.ExportManifest(), disk.ExportManifest());
                var diskSupervisor = new ConfidentialPartitionSupervisor(disk, disk.ExportDigest(), link,
                    Open(directory), id =>
                    {
                        accessed.Add(id);
                        return Open(id == identities["A"] ? first : second);
                    });
                Assert.Equal(ConfidentialInvocationStatus.Trapped,
                    diskSupervisor.InvokeLazy(diskSupervisor.Issue(main, [] )).Status);
                Assert.Empty(accessed);
                Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
                    diskSupervisor.InvokeLazy(diskSupervisor.Issue(main, [firstGrant, secondGrant])));
                Assert.Equal(new[] { identities["A"], identities["B"] }, accessed.ToArray());
                Assert.Equal(ConfidentialPartitionCodec.Encode(withLocal), ConfidentialPartitionCodec.Encode(disk));
            }
            var closed = ConfidentialPartitionCodec.OpenFile(packageFile, withLocal.ExportDigest());
            closed.Dispose();
            Assert.Throws<ObjectDisposedException>(() => closed.ExportEntity(1));
            Assert.Throws<CryptographicException>(() => ConfidentialPartitionCodec.OpenFile(packageFile, new byte[32]));
            byte[] corrupted = File.ReadAllBytes(packageFile); corrupted[^1] ^= 1;
            File.WriteAllBytes(packageFile, corrupted);
            Assert.Throws<CryptographicException>(() => ConfidentialPartitionCodec.OpenFile(packageFile, withLocal.ExportDigest()));
        }
        finally { File.Delete(packageFile); }
        var requested = new List<Guid>();
        var supervisor = new ConfidentialPartitionSupervisor(package, package.ExportDigest(), link,
            Open(directory), id =>
            {
                requested.Add(id);
                return Open(id == identities["A"] ? first : second);
            });
        var denied = supervisor.Issue(main, []);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.Invoke(denied).Status);
        Assert.Empty(requested);
        Assert.Throws<CryptographicException>(() => supervisor.Invoke(denied));
        var partial = supervisor.Issue(main, [firstGrant]);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.Invoke(partial).Status);
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        var full = supervisor.Issue(main, [firstGrant, secondGrant]);
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            supervisor.Invoke(full));
        Assert.Equal(new[] { identities["A"], identities["B"] }, requested.ToArray());
        requested.Clear();
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.InvokeLazy(supervisor.Issue(main, [secondGrant])).Status);
        Assert.Empty(requested);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.InvokeLazy(supervisor.Issue(main, [firstGrant])).Status);
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            supervisor.InvokeLazy(supervisor.Issue(main, [firstGrant, secondGrant])));
        Assert.Equal(new[] { identities["A"], identities["B"] }, requested.ToArray());
        requested.Clear();
        // Distinct capabilities share one residency, never one call grant.
        foreach (bool parallel in new[] { false, true })
        {
            var batch = supervisor.InvokeBatchLazy([
                supervisor.Issue(main, [firstGrant, secondGrant]),
                supervisor.Issue(main, []),
                supervisor.Issue(main, [firstGrant]),
                supervisor.Issue(main, [firstGrant, secondGrant])], parallel: parallel);
            Assert.Equal(new[]
            {
                new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
                new ConfidentialInvocationResult(ConfidentialInvocationStatus.Trapped, null),
                new ConfidentialInvocationResult(ConfidentialInvocationStatus.Trapped, null),
                new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42)
            }, batch.ToArray());
            Assert.Equal(new[] { identities["A"], identities["B"] }, requested.ToArray());
            requested.Clear();
        }
        ConfidentialPartitionInvocation[] FreshBatch() =>
        [
            supervisor.Issue(main, [firstGrant, secondGrant]),
            supervisor.Issue(main, []),
            supervisor.Issue(main, [firstGrant]),
            supervisor.Issue(main, [secondGrant, firstGrant])
        ];
        IReadOnlyList<ConfidentialRevocationRequest> RevokeB(ulong round) =>
            round == 5 ? [new(identities["B"], ConfidentialRevocationKind.NewResidences)] : [];
        var serialReceipt = supervisor.RecordBatchLazy(FreshBatch(), parallel: false, externalRevocations: RevokeB);
        var serialRequests = requested.ToArray();
        requested.Clear();
        var parallelReceipt = supervisor.RecordBatchLazy(FreshBatch(), parallel: true, externalRevocations: RevokeB);
        Assert.Equal(serialReceipt.Results.ToArray(), parallelReceipt.Results.ToArray());
        Assert.Equal(serialReceipt.Receipt.Configuration, parallelReceipt.Receipt.Configuration);
        Assert.Equal(serialReceipt.Receipt.OutcomeDigest, parallelReceipt.Receipt.OutcomeDigest);
        Assert.Equal(serialReceipt.Receipt.Journal.ToArray(), parallelReceipt.Receipt.Journal.ToArray());
        Assert.Single(serialReceipt.Receipt.Journal);
        Assert.Equal(serialRequests, requested.ToArray());
        requested.Clear();
        Assert.Equal(serialReceipt.Results.ToArray(),
            supervisor.ReplayBatchLazy(FreshBatch(), serialReceipt.Receipt, parallel: true).ToArray());
        Assert.Equal(serialRequests, requested.ToArray());
        requested.Clear();
        Assert.Equal(parallelReceipt.Results.ToArray(),
            supervisor.ReplayBatchLazy(FreshBatch(), parallelReceipt.Receipt, parallel: false).ToArray());
        Assert.Equal(serialRequests, requested.ToArray());
        requested.Clear();
        var reordered = FreshBatch();
        (reordered[0], reordered[1]) = (reordered[1], reordered[0]);
        Assert.Throws<CryptographicException>(() => supervisor.ReplayBatchLazy(reordered, serialReceipt.Receipt));
        Assert.Throws<CryptographicException>(() => supervisor.ReplayBatchLazy(FreshBatch(), serialReceipt.Receipt, quantum: 4));
        Assert.Empty(requested);
        // Last-residence race: context 1 starts at protected A, context 2
        // calls A exactly when context 1 retires. At quantum 1, three NOPs
        // delay the call until round 6 (Enter, Scope, Push, ReturnPending,
        // ScopeLeave, Return). NewResidences forbids reopening, not reuse.
        const string raceSource = """
            module (name:"residence-race", version:"1", author:"Ubytec")
            {
                public secret func A() -> t_int64 {
                    push 42
                    return
                }
                public func Late() -> t_int64 {
                    nop
                    nop
                    nop
                    call A
                    return
                }
            }
            """;
        Guid raceA = Guid.Empty;
        var racePackage = ConfidentialEntityPartitioner.Compile(raceSource, "vendor", link, Policy(directory),
            entry => { raceA = entry.DeclarationId; return Policy(first); }, sender);
        Guid late = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations(raceSource)
            .Functions.Single(x => x.Name == "Late").ID;
        var raceGrant = new ConfidentialProtectedCallGrant(late, 3, raceA);
        var raceSupervisor = new ConfidentialPartitionSupervisor(racePackage, racePackage.ExportDigest(), link,
            Open(directory), id => { requested.Add(id); return Open(first); });
        ConfidentialPartitionInvocation[] RaceBatch(bool reverse = false)
        {
            var root = raceSupervisor.Issue(raceA, [], allowProtectedEntry: true);
            var delayed = raceSupervisor.Issue(late, [raceGrant]);
            return reverse ? [delayed, root] : [root, delayed];
        }
        var raceRules = new[] { new ConfidentialRevocation(raceA, 3, ConfidentialRevocationKind.NewResidences) };
        var retiredFirst = raceSupervisor.RecordBatchLazy(RaceBatch(), parallel: false, quantum: 1,
            revocations: raceRules);
        Assert.Equal(ConfidentialInvocationStatus.Completed, retiredFirst.Results[0].Status);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, retiredFirst.Results[1].Status);
        Assert.Equal(new[] { raceA }, requested.ToArray());
        requested.Clear();
        Assert.Equal(retiredFirst.Results.ToArray(), raceSupervisor.ReplayBatchLazy(RaceBatch(),
            retiredFirst.Receipt, parallel: true, quantum: 1, revocations: raceRules).ToArray());
        Assert.Equal(new[] { raceA }, requested.ToArray());
        requested.Clear();
        // Reverse ordinal order: the delayed call commits before the last
        // original activation retires, so no new residence is needed.
        Assert.All(raceSupervisor.InvokeBatchLazy(RaceBatch(reverse: true), quantum: 1,
            revocations: raceRules), x => Assert.Equal(ConfidentialInvocationStatus.Completed, x.Status));
        Assert.Equal(new[] { raceA }, requested.ToArray());
        requested.Clear();
        var revokeBatch = supervisor.InvokeBatchLazy([
            supervisor.Issue(main, [firstGrant, secondGrant]),
            supervisor.Issue(main, [firstGrant, secondGrant])],
            externalRevocations: round => round == 5
                ? [new(identities["A"], ConfidentialRevocationKind.AbortActive)] : []);
        Assert.All(revokeBatch, x => Assert.Equal(ConfidentialInvocationStatus.Revoked, x.Status));
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        var duplicate = supervisor.Issue(main, [firstGrant]);
        Assert.Throws<CryptographicException>(() => supervisor.InvokeBatchLazy([duplicate, duplicate]));
        Assert.Empty(requested);
        // Prevent new activations before a body key is ever requested.
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.InvokeLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), revocations:
            [new(identities["A"], 1, ConfidentialRevocationKind.NewActivations)]).Status);
        Assert.Empty(requested);
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.InvokeLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), revocations:
            [new(identities["A"], 1, ConfidentialRevocationKind.NewResidences)]).Status);
        Assert.Empty(requested);
        // A is admitted on round 3 and enters on round 4. Abort before its first guest instruction.
        Assert.Equal(ConfidentialInvocationStatus.Revoked, supervisor.InvokeLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), revocations:
            [new(identities["A"], 5, ConfidentialRevocationKind.AbortActive)]).Status);
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        // Closing admission alone does not terminate an existing activation.
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            supervisor.InvokeLazy(supervisor.Issue(main, [firstGrant, secondGrant]), revocations:
            [new(identities["A"], 5, ConfidentialRevocationKind.NewActivations)]));
        Assert.Equal(new[] { identities["A"], identities["B"] }, requested.ToArray());
        requested.Clear();
        // Live host input is polled only between rounds, before the next turn.
        Assert.Equal(ConfidentialInvocationStatus.Revoked, supervisor.InvokeLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), externalRevocations: round =>
                round == 5 ? [new(identities["A"], ConfidentialRevocationKind.AbortActive)] : []).Status);
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        Assert.Equal(ConfidentialInvocationStatus.Trapped, supervisor.InvokeLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), externalRevocations: round =>
                round == 1 ? [new(identities["A"], ConfidentialRevocationKind.NewActivations),
                    new(identities["B"], ConfidentialRevocationKind.NewResidences)] : []).Status);
        Assert.Empty(requested);
        Assert.Throws<CryptographicException>(() => supervisor.InvokeLazy(
            supervisor.Issue(main, [firstGrant]), externalRevocations: _ =>
                [new(Guid.Empty, ConfidentialRevocationKind.AbortActive)]));
        Assert.Empty(requested);
        var recorded = supervisor.RecordLazy(supervisor.Issue(main, [firstGrant, secondGrant]),
            externalRevocations: round => round == 5
                ? [new(identities["A"], ConfidentialRevocationKind.AbortActive)] : []);
        Assert.Equal(ConfidentialInvocationStatus.Revoked, recorded.Result.Status);
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        Assert.Equal(recorded.Result, supervisor.ReplayLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), recorded.Receipt));
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        Assert.Throws<CryptographicException>(() => supervisor.ReplayLazy(
            supervisor.Issue(main, [firstGrant]), recorded.Receipt));
        Assert.Throws<CryptographicException>(() => supervisor.ReplayLazy(
            supervisor.Issue(main, [firstGrant, secondGrant]), recorded.Receipt, quantum: 4));
        Assert.Empty(requested);
        var fresh = supervisor.Issue(main, [secondGrant, firstGrant]);
        Assert.Equal(recorded.Result, supervisor.ReplayLazy(fresh, recorded.Receipt));
        Assert.Throws<CryptographicException>(() => supervisor.ReplayLazy(fresh, recorded.Receipt));
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        // Re-enter after retirement: A and B must both open again.
        Assert.Equal(new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42),
            supervisor.InvokeLazy(supervisor.Issue(main, [firstGrant, secondGrant])));
        Assert.Equal(new[] { identities["A"], identities["B"] }, requested.ToArray());
        requested.Clear();
        Assert.Throws<CryptographicException>(() => supervisor.Invoke(supervisor.Issue(main,
            [firstGrant with { InstructionOrdinal = 99 }])));
        Assert.Equal(new[] { identities["A"] }, requested.ToArray());
        requested.Clear();
        byte[] pin = package.ExportDigest();
        var authorityStore = new TestAuthorityStore(ConfidentialAuthorityCheckpoint.Create(pin));
        ConfidentialPartitionSupervisor NewSupervisor() => new(package, pin, link, Open(directory), id =>
        {
            requested.Add(id);
            return Open(id == identities["A"] ? first : second);
        }, authorityStore);
        var persistent = NewSupervisor();
        var oldReceipt = persistent.RecordLazy(persistent.Issue(main, [firstGrant, secondGrant]));
        Assert.Equal(ConfidentialInvocationStatus.Completed, oldReceipt.Result.Status);
        requested.Clear();
        var issuedBeforeRevocation = persistent.Issue(main, [firstGrant, secondGrant]);
        var revokedCheckpoint = authorityStore.Current.Revoke(identities["A"], ConfidentialRevocationKind.NewResidences);
        authorityStore.Current = ConfidentialAuthorityCheckpoint.Import(revokedCheckpoint.ExportCanonical(),
            pin, revokedCheckpoint.ExportDigest());
        Assert.Equal(ConfidentialInvocationStatus.Trapped, persistent.InvokeLazy(issuedBeforeRevocation).Status);
        Assert.Empty(requested);
        var restarted = NewSupervisor();
        Assert.Equal(ConfidentialInvocationStatus.Trapped,
            restarted.InvokeLazy(restarted.Issue(main, [firstGrant, secondGrant])).Status);
        Assert.Throws<CryptographicException>(() => restarted.Invoke(restarted.Issue(main, [firstGrant, secondGrant])));
        Assert.Throws<CryptographicException>(() => restarted.ReplayLazy(
            restarted.Issue(main, [firstGrant, secondGrant]), oldReceipt.Receipt));
        Assert.Empty(requested);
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
