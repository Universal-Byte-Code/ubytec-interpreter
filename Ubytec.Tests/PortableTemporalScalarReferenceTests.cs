using Ubytec.Language.AST;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableTemporalScalarReferenceTests
{
    private static byte[] Image(string body)
    {
        var source = SourceCompiler.Compile($$"""
            module (name:"temporal-scalar", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    {{body}}
                }
            }
            """, emitProcessEntryPoint: false);
        return PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
    }

    [Fact]
    public void SecretCallTaintsPublicCallerForTheRestOfItsContextButNotIndependentRoots()
    {
        var source = SourceCompiler.Compile("""
            module (name:"scalar-flow", version:"1", author:"Ubytec")
            {
                func Main() -> t_int64 {
                    call Hidden;
                    push 1;
                    add;
                    return;
                }
                func Hidden() -> t_int64 {
                    push 42;
                    return;
                }
                func Independent() -> t_int64 {
                    push 7;
                    return;
                }
            }
            """, emitProcessEntryPoint: false);
        byte[] image = PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
        PortableScalarOutcome Run(bool parallel) => PortableTemporalScalarReference.RunCore(image,
            [0, 2], 1, 1000, 1000, parallel, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: slot => slot == 1);
        using var serial = Run(false);
        using var parallel = Run(true);
        Assert.Equal(new ulong?[] { 43, 7 }, serial.Results.ToArray());
        Assert.Equal(serial.SemanticState.Trace.ToArray(), parallel.SemanticState.Trace.ToArray());
        var caller = serial.PublicResults[0];
        var independent = serial.PublicResults[1];
        Assert.Equal(PortableEventVisibility.Secret, caller.Visibility);
        Assert.Null(caller.Value);
        Assert.Equal(PortableEventVisibility.Public, independent.Visibility);
        Assert.Equal(7UL, independent.Value);
        var turns = serial.Trace.Where(x => x.Event.Id.Context == caller.Context).ToArray();
        int call = Array.FindIndex(turns, x => x.Kind == PortableScalarBoundaryKind.Call);
        Assert.True(call > 0);
        Assert.All(turns.Take(call), x => Assert.Equal(PortableEventVisibility.Public, x.Event.Visibility));
        Assert.All(turns.Skip(call), x => Assert.Equal(PortableEventVisibility.Secret, x.Event.Visibility));
        Assert.Contains(turns.Skip(call), x => x.Result == 43);
        Assert.All(serial.Trace.Where(x => x.Event.Id.Context == independent.Context),
            x => Assert.Equal(PortableEventVisibility.Public, x.Event.Visibility));
        Assert.DoesNotContain(serial.PublicTimeline, x => x.PublicEvent?.Scalar?.Result == 43);
        var trustedResults = serial.Results;
        serial.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = trustedResults[0]; });
        Assert.Null(serial.PublicResults[0].Value);
        Assert.Equal(7UL, serial.PublicResults[1].Value);
    }

    [Fact]
    public void BinaryReplayDigestIsDeterministicAndDomainSeparatedAcrossProtectionModes()
    {
        using var outcome = PortableTemporalScalarReference.RunCore(Image("push 42;\nreturn;"),
            [0, 0], 1, 1000, 1000, true, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: _ => true);
        using var again = PortableTemporalScalarReference.RunCore(Image("push 42;\nreturn;"),
            [0, 0], 1, 1000, 1000, false, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: _ => true);
        var result = new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42);
        ConfidentialInvocationResult[] batch = [result, new(ConfidentialInvocationStatus.Trapped, null)];
        var snapshot = outcome.SemanticState;
        Assert.True(PortableSnapshotTrace.ReplayEquals(snapshot.Trace, again.SemanticState.Trace));
        Assert.Equal(ConfidentialReplayReceipt.Digest(snapshot, result),
            ConfidentialReplayReceipt.Digest(again.SemanticState, result));
        Assert.Equal(ConfidentialBatchReplayReceipt.Digest(snapshot, batch),
            ConfidentialBatchReplayReceipt.Digest(again.SemanticState, batch));

        using var history = new PortableProtectedSequence<string>();
        using var other = new PortableProtectedSequence<string>();
        for (int i = 0; i < 257; i++)
        {
            string row = i + ": ñ\n" + new string('x', i == 128 ? 65536 : 17);
            history.Add(row, i % 2 == 0);
            other.Add(row, i % 2 != 0);
        }
        history.Seal();
        other.Seal();
        var expanded = snapshot with { Trace = history };
        Assert.Equal(ConfidentialReplayReceipt.Digest(expanded, result),
            ConfidentialReplayReceipt.Digest(snapshot with { Trace = other }, result));
        byte[] digest = ConfidentialReplayReceipt.Digest(snapshot, result);
        Assert.Equal(32, digest.Length);
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(null, result));
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(snapshot, result with { Value = 43 }));
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(snapshot, result with { Value = null }));
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(snapshot with { Round = snapshot.Round + 1 }, result));
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(snapshot with { NominalPolicyDigest = "other" }, result));
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(snapshot with { Trace = snapshot.Trace.ToArray() }, result));
        Assert.NotEqual(digest, ConfidentialReplayReceipt.Digest(expanded, result));
        Assert.NotEqual(digest, ConfidentialBatchReplayReceipt.Digest(snapshot, [result]));
        Assert.NotEqual(ConfidentialBatchReplayReceipt.Digest(snapshot, batch),
            ConfidentialBatchReplayReceipt.Digest(snapshot, batch.Reverse().ToArray()));
    }

    [Fact]
    public void ResultCollectorReadsExactlyOnceInAdmissionOrder()
    {
        var contexts = Enumerable.Range(1, 3)
            .Select(i => new PortableRuntimeContextId(Guid.Empty, (ulong)i)).ToArray();
        var reads = new List<int>();
        using var results = new PortableScalarResultStorage(contexts.Length, i =>
        {
            reads.Add(i);
            return i == 1 ? null : (ulong)(i + 42);
        }, contexts, context => context.Ordinal == 1 ? PortableEventVisibility.Public : PortableEventVisibility.Secret);
        Assert.Equal(new[] { 0, 1, 2 }, reads);
        Assert.Equal(new ulong?[] { 42, null, 44 }, results.ToArray());
        Assert.Equal(new ulong?[] { 42, null, null }, results.PublicResults.Select(x => x.Value));
        Assert.Equal(new[] { 0, 1, 2 }, reads);
    }

    [Fact]
    public void ProtectedScalarResultCodecHasCanonicalFixedExtent()
    {
        foreach (ulong? value in new ulong?[] { null, 0, 42, ulong.MaxValue })
        {
            var cell = new PortableScalarResultStorage.Cell(value);
            byte[] bytes = PortableEventBinaryCodec.EncodeProtected(cell);
            Assert.Equal(9, bytes.Length);
            Assert.Equal(cell, PortableEventBinaryCodec.DecodeProtected<PortableScalarResultStorage.Cell>(bytes));
            Assert.Throws<InvalidDataException>(() => PortableEventBinaryCodec.DecodeProtected<PortableScalarResultStorage.Cell>(bytes[..8]));
            Assert.Throws<InvalidDataException>(() => PortableEventBinaryCodec.DecodeProtected<PortableScalarResultStorage.Cell>(bytes.Concat(new byte[] { 0 }).ToArray()));
        }
        byte[] noncanonical = new byte[9];
        noncanonical[1] = 1;
        Assert.Throws<InvalidDataException>(() => PortableEventBinaryCodec.DecodeProtected<PortableScalarResultStorage.Cell>(noncanonical));
        noncanonical[0] = 2;
        Assert.Throws<InvalidDataException>(() => PortableEventBinaryCodec.DecodeProtected<PortableScalarResultStorage.Cell>(noncanonical));
        Assert.Throws<NotSupportedException>(() => PortableEventBinaryCodec.EncodeProtected(new object()));
    }

    [Fact]
    public void ProtectedHistorySerializesLogicalValuesAndRetiresSecretReads()
    {
        using var first = new PortableProtectedSequence<string>();
        using var second = new PortableProtectedSequence<string>();
        foreach (var history in new[] { first, second })
        {
            history.Add("public", false);
            history.Add("secret", true);
            history.Seal();
        }
        Assert.Equal(first.ToArray(), second.ToArray());
        Assert.Equal("[\"public\",\"secret\"]", System.Text.Json.JsonSerializer.Serialize((IReadOnlyList<string>)first));
        Assert.Throws<InvalidOperationException>(() => first.Add("late", true));
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = first[1]; });
        Assert.Throws<ObjectDisposedException>(() => { _ = first.Count; });
        Assert.Throws<ObjectDisposedException>(() => first.ToArray());
        using var empty = new PortableProtectedSequence<string>();
        empty.Seal();
        empty.Dispose();
        Assert.Throws<ObjectDisposedException>(() => empty.ToArray());
        Assert.Throws<ObjectDisposedException>(() =>
            PortableProtectedSequence<string>.Copy(empty, _ => true));

        using var outcome = PortableTemporalScalarReference.RunCore(Image("push 42;\nreturn;"),
            [0], 1, 1000, 1000, false, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: _ => true);
        Assert.IsType<PortableProtectedSequence<PortableScalarBoundary>>(outcome.Trace);
        Assert.IsType<PortableSnapshotTrace>(outcome.SemanticState.Trace);
        Assert.Contains(outcome.Trace, x => x.Result == 42);
        var trace = outcome.Trace;
        var replay = outcome.TakeSemanticState();
        using (replay)
        {
            outcome.Dispose();
            Assert.Throws<ObjectDisposedException>(() => { _ = trace[0]; });
            Assert.NotEmpty(replay.Trace);
        }
        Assert.Throws<ObjectDisposedException>(() => { _ = replay.Trace[0]; });
    }

    [Fact]
    public void ObservationCapabilitiesRevealOnlyExactGrantedEventsAndPreserveOrder()
    {
        byte[] image = Image("push 42;\nreturn;");
        PortableScalarOutcome Run() => PortableTemporalScalarReference.RunCore(image,
            [0, 0], 1, 1000, 1000, true, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: _ => true);
        var outcome = Run();
        var issuer = outcome.CreateObservationAuthority();
        var other = Run().CreateObservationAuthority();
        var secret = outcome.Trace.First(b => b.Event.Scalar?.Result == 42).Event;
        var hidden = outcome.Trace.First(b => b.Event.Id != secret.Id).Event;
        var publicId = issuer.PublicTimeline.First(e => e.PublicEvent is not null).Id;
        var read = issuer.Issue([secret.Id]);
        var independent = issuer.Issue([hidden.Id]);
        var unprivileged = issuer.Issue([]);
        Assert.Equal(secret, read.Read(secret.Id));
        Assert.NotNull(read.Read(publicId));
        Assert.Throws<System.Security.SecurityException>(() => read.Read(hidden.Id));
        Assert.Throws<System.Security.SecurityException>(() => unprivileged.Read(secret.Id));
        Assert.Throws<System.Security.SecurityException>(() => other.Issue([secret.Id]));
        Assert.Throws<System.Security.SecurityException>(() => issuer.Issue([publicId]));
        Assert.Throws<System.Security.SecurityException>(() => issuer.Issue([secret.Id, secret.Id]));
        Assert.Throws<System.Security.SecurityException>(() => other.Revoke(read));

        var projection = read.ProjectTimeline();
        Assert.Equal(issuer.PublicTimeline.Select(e => e.Id), projection.Select(e => e.Order.Id));
        Assert.Equal(issuer.PublicTimeline.Select(e => e.CommitSequence), projection.Select(e => e.Order.CommitSequence));
        Assert.Equal(issuer.PublicTimeline.Select(e => e.LogicalTime), projection.Select(e => e.Order.LogicalTime));
        Assert.All(projection.Where(e => e.Order.Visibility == PortableEventVisibility.Secret &&
            e.Order.Id != secret.Id), e => Assert.Null(e.Payload));
        var disclosed = Assert.Single(projection, e => e.Order.Id == secret.Id);
        Assert.Null(disclosed.Order.PublicEvent);
        Assert.Equal(secret, disclosed.Payload);
        Assert.All(unprivileged.ProjectTimeline().Where(e => e.Order.Visibility == PortableEventVisibility.Secret),
            e => Assert.Null(e.Payload));

        issuer.Revoke(read);
        issuer.Revoke(read);
        Assert.Throws<System.Security.SecurityException>(() => read.Read(secret.Id));
        Assert.Throws<System.Security.SecurityException>(() => read.ProjectTimeline());
        Assert.Equal(hidden, independent.Read(hidden.Id));
        Assert.Equal(secret, disclosed.Payload); // prior disclosure cannot be withdrawn
        Assert.All(issuer.PublicTimeline.Where(e => e.Visibility == PortableEventVisibility.Secret),
            e => Assert.Null(e.PublicEvent));
    }

    [Fact]
    public void EncryptedObservationPayloadAuthenticatesOrderAndRetirementInvalidatesGrants()
    {
        byte[] image = Image("push 42;\nreturn;");
        var outcome = PortableTemporalScalarReference.RunCore(image,
            [0], 1, 1000, 1000, false, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: _ => true);
        using var issuer = outcome.CreateObservationAuthority();
        var secret = outcome.Trace.First(b => b.Event.Scalar?.Result == 42).Event;
        var order = secret.ProjectPublic();
        using var cipher = new System.Security.Cryptography.AesGcm(new byte[32], 16);
        var encrypted = PortableEncryptedEventPayload.Seal(cipher, secret, order, 1);
        Assert.Equal(secret, encrypted.Open(cipher, order));
        Assert.Throws<System.Security.Cryptography.AuthenticationTagMismatchException>(() =>
            encrypted.Open(cipher, order with { LogicalTime = order.LogicalTime + 1 }));
        var corrupt = encrypted with { Ciphertext = encrypted.Ciphertext.ToArray() };
        corrupt.Ciphertext[0] ^= 1;
        Assert.Throws<System.Security.Cryptography.AuthenticationTagMismatchException>(() => corrupt.Open(cipher, order));
        var capability = issuer.Issue([secret.Id]);
        var disclosed = capability.Read(secret.Id);
        issuer.Dispose();
        Assert.Throws<System.Security.SecurityException>(() => capability.Read(secret.Id));
        Assert.Throws<System.Security.SecurityException>(() => issuer.Issue([]));
        Assert.Equal(secret, disclosed);
        Assert.Equal(order.Id, issuer.PublicTimeline.Single(e => e.Id == secret.Id).Id);
    }

    [Fact]
    public void SecretEventsKeepOrderAndDependenciesWithoutPublicPayload()
    {
        byte[] image = Image("push 42;\nreturn;");
        PortableScalarOutcome Run(bool parallel) => PortableTemporalScalarReference.RunCore(image,
            [0, 0], 1, 1000, 1000, parallel, 32, 8, PortableExecutionProfile.DirectOnly, null,
            isSecretFunction: slot => slot == 0);
        var serial = Run(false);
        var concurrent = Run(true);
        Assert.Equal(new ulong?[] { 42, 42 }, serial.Results.ToArray());
        Assert.Equal(serial.SemanticState.Trace.ToArray(), concurrent.SemanticState.Trace.ToArray());
        Assert.All(serial.Trace, boundary => Assert.Equal(PortableEventVisibility.Secret, boundary.Event.Visibility));
        Assert.Contains(serial.Trace, boundary => boundary.Event.Scalar?.Result == 42);
        Assert.Equal(Enumerable.Range(1, serial.PublicTimeline.Count).Select(i => (ulong)i),
            serial.PublicTimeline.Select(e => e.CommitSequence));
        Assert.Equal(serial.Trace.Count + 2, serial.PublicTimeline.Count);
        Assert.All(serial.PublicTimeline.Take(2), e => Assert.NotNull(e.PublicEvent));
        foreach (var e in serial.PublicTimeline.Skip(2))
        {
            Assert.Equal(PortableEventVisibility.Secret, e.Visibility);
            Assert.Null(e.PublicEvent);
            var full = serial.Trace.Single(b => b.Event.Id == e.Id).Event;
            Assert.Equal(full.CommitSequence, e.CommitSequence);
            Assert.Equal(full.LogicalTime, e.LogicalTime);
            foreach (var predecessor in e.Dependencies)
                Assert.Contains(serial.PublicTimeline, cause => cause.Id == predecessor && cause.CommitSequence < e.CommitSequence);
        }
        Assert.NotEmpty(serial.PublicTimeline[2].Dependencies);
        var clear = PortableTemporalScalarReference.Run(image, [0]);
        Assert.All(clear.PublicTimeline, e => Assert.NotNull(e.PublicEvent));
    }

    [Fact]
    public void CommonCorePreservesResultsAcrossSourceAndVerifiedPortablePlans()
    {
        const string body = """
            t_int64 x 42;
            t_int64 y 73;
            load x;
            dup;
            swap;
            pop;
            store x;
            if @x == 42;
                load x;
            else;
                load y;
            end;
            return;
            """;
        var source = Ubytec.Language.Operations.ManagedReferenceProgram.Compile(
            "module (name:\"common-core\", version:\"0.1\", author:\"Ubytec\")\n{\nfunc Main() -> t_int64\n{\n" +
            body + "\n}\n}");
        var portable = PortableTemporalScalarReference.Run(Image(body), [0], quantum: 1);
        Assert.Equal(42, source.Run().Bits);
        Assert.Equal(42UL, Assert.Single(portable.Results));
    }

    [Fact]
    public void ActualPortableInstructionsConsumeFuelAndShareStaticNotDynamicIdentity()
    {
        byte[] image = Image("push 20;\npush 22;\nadd;\nreturn;");
        var outcome = PortableTemporalScalarReference.Run(image, [0, 0], quantum: 2);
        Assert.Equal(new ulong?[] { 42, 42 }, outcome.Results.ToArray());
        var kinds = new[] { PortableScalarBoundaryKind.Enter, PortableScalarBoundaryKind.ScopeEnter,
            PortableScalarBoundaryKind.Budget, PortableScalarBoundaryKind.ReturnPending,
            PortableScalarBoundaryKind.ScopeLeave, PortableScalarBoundaryKind.Return,
            PortableScalarBoundaryKind.Terminate };
        Assert.Equal(Enumerable.Range(1, 7).SelectMany(round => new[] { (ulong)round, (ulong)round }), outcome.Trace.Select(e => e.Round));
        Assert.Equal(kinds.SelectMany(kind => new[] { kind, kind }), outcome.Trace.Select(e => e.Kind));
        Assert.Equal(new ulong[] { 0, 0, 0, 0, 2, 2, 4, 4, 4, 4, 4, 4, 4, 4 }, outcome.Trace.Select(e => e.Fuel));
        Assert.Equal(Enumerable.Range(0, 7).SelectMany(_ => new ulong[] { 1, 2 }), outcome.Trace.Select(e => e.Event.Id.Context.Ordinal));
        Assert.Equal(Enumerable.Range(3, 14).Select(i => (ulong)i), outcome.Trace.Select(e => e.Event.CommitSequence));
        Assert.Equal(Enumerable.Range(2, 7).SelectMany(i => new[] { (ulong)i, (ulong)i + 1 }), outcome.Trace.Select(e => e.Event.LogicalTime));
        Assert.Equal(PortableBinaryVerifier.IdentifyInstruction(image, 0, 10), outcome.Trace[4].Occurrence);
        Assert.Equal(outcome.Trace[4].Occurrence, outcome.Trace[5].Occurrence);
        Assert.NotEqual(outcome.Trace[4].Event.Id, outcome.Trace[5].Event.Id);
        var again = PortableTemporalScalarReference.Run(image, [0, 0], quantum: 2, parallel: true);
        Assert.Equal(Normalize(outcome), Normalize(again));
        Assert.Equal(outcome.SemanticState.Trace.ToArray(), again.SemanticState.Trace.ToArray());
        Assert.Equal(outcome.SemanticState.Contexts.ToArray(), again.SemanticState.Contexts.ToArray());
        Assert.NotEqual(outcome.Trace[0].Event.Id.Context.Session, again.Trace[0].Event.Id.Context.Session);

        var native = PortableX64Backend.Compile(image);
        Assert.Equal(42L, Assert.Single(NativeStack.Run(
            $"call {native.GetFunctionLabel(0)}\npush rax", 1, native.Assembly)));
    }

    [Fact]
    public void ExplicitTrapConsumesFuelAndAbortsOnSeparateBoundary()
    {
        var outcome = PortableTemporalScalarReference.Run(Image("trap;"), [0], quantum: 1);
        Assert.Null(Assert.Single(outcome.Results));
        Assert.Equal(new[] { PortableScalarBoundaryKind.Enter, PortableScalarBoundaryKind.ScopeEnter,
            PortableScalarBoundaryKind.Trap, PortableScalarBoundaryKind.ScopeLeave,
            PortableScalarBoundaryKind.Abort, PortableScalarBoundaryKind.Terminate }, outcome.Trace.Select(e => e.Kind));
        Assert.Equal(new ulong[] { 0, 0, 1, 1, 1, 1 }, outcome.Trace.Select(e => e.Fuel));
        Assert.Equal(0U, outcome.Trace[2].Occurrence!.Value.InstructionOffset);
        Assert.Equal(PortableLifecycleKind.Abort, outcome.Trace[4].Event.Lifecycle!.Value.Kind);
    }

    [Fact]
    public void LoopTransfersChargeOnlyAttemptedInstructionsAndReturnBeatsBudget()
    {
        var outcome = PortableTemporalScalarReference.Run(
            Image("loop;\nnop;\nbreak;\nend;\npush 42;\nreturn;"), [0], quantum: 2);
        Assert.Equal(42UL, Assert.Single(outcome.Results));
        Assert.Equal(new[] { PortableScalarBoundaryKind.Enter, PortableScalarBoundaryKind.ScopeEnter,
            PortableScalarBoundaryKind.ScopeTransfer, PortableScalarBoundaryKind.ScopeEnter,
            PortableScalarBoundaryKind.ScopeTransfer, PortableScalarBoundaryKind.ScopeLeave,
            PortableScalarBoundaryKind.ReturnPending, PortableScalarBoundaryKind.ScopeLeave,
            PortableScalarBoundaryKind.Return, PortableScalarBoundaryKind.Terminate }, outcome.Trace.Select(e => e.Kind));
        Assert.Equal(new ulong[] { 0, 0, 1, 1, 3, 3, 5, 5, 5, 5 }, outcome.Trace.Select(e => e.Fuel));

        var exact = PortableTemporalScalarReference.Run(Image("nop;\npush 42;\nreturn;"), [0], quantum: 3);
        Assert.DoesNotContain(exact.Trace, e => e.Kind == PortableScalarBoundaryKind.Budget);
        Assert.Equal(3UL, exact.Trace.Single(e => e.Kind == PortableScalarBoundaryKind.Return).Fuel);
    }

    [Theory]
    [InlineData("push 2;\nswitch;\nbranch 1;\npush 7;\nend;\nbranch 2;\npush 42;\nend;\ndefault;\npush 9;\nend;\nreturn;", 42, 5)]
    [InlineData("push 3;\nswitch;\nbranch 1;\npush 7;\nend;\ndefault;\npush 42;\nend;\nreturn;", 42, 5)]
    [InlineData("push 42;\npush 3;\nswitch;\nbranch 1;\nnop;\nend;\nend;\nreturn;", 42, 4)]
    [InlineData("push 42;\npush 1;\nswitch;\nbranch 1;\nbreak;\nend;\nend;\nreturn;", 42, 5)]
    [InlineData("default;\nreturn;", 1, 2)]
    public void SwitchDispatchChargesOnlyExecutedInstructions(string body, long expected, int fuel)
    {
        byte[] image = Image(body);
        var outcome = PortableTemporalScalarReference.Run(image, [0], quantum: 1);
        Assert.Equal((ulong)expected, Assert.Single(outcome.Results));
        Assert.Equal((ulong)fuel, outcome.Trace.Single(e => e.Kind == PortableScalarBoundaryKind.Return).Fuel);
        var native = PortableX64Backend.Compile(image);
        Assert.Equal(expected, Assert.Single(NativeStack.Run(
            $"call {native.GetFunctionLabel(0)}\npush rax", 1, native.Assembly)));
    }

    [Fact]
    public void PureLoopAndContinueCannotEscapeEventBudget()
    {
        foreach (string body in new[] { "loop;\nnop;\nend;", "loop;\ncontinue;\nend;" })
        {
            byte[] image = Image(body + "\npush 42;\nreturn;");
            var error = Assert.Throws<InvalidOperationException>(() =>
                PortableTemporalScalarReference.Run(image, [0], quantum: 2, maxEvents: 5));
            Assert.Contains("Publication resource limit", error.Message);
        }
    }

    [Fact]
    public void LexicalInspectionDistinguishesLoopTemplateFromIteration()
    {
        var image = Image("loop;\nt_int64 x 42;\nload x;\npop;\ncontinue;\nend;\npush 42;\nreturn;");
        var plan = PortableTemporalScalarReference.InspectLexicalScopes(image, 0);
        int declaration = Assert.Single(plan.DeclarationSites);
        int region = plan.Owner(0)[^1];
        Assert.NotEqual(-1, region);
        Assert.False(plan.IsVisible(0, declaration));
        Assert.True(plan.IsVisible(0, declaration + 1));
        Assert.False(plan.IsVisible(0, plan.Regions.Count - 1));
        int[] backEdges = Enumerable.Range(0, plan.Reentries.Count)
            .Where(i => plan.Reentries[i] == region).ToArray();
        Assert.Equal(2, backEdges.Length);
        foreach (int edge in backEdges)
        {
            var steps = plan.Transfer(edge, plan.Targets[edge]);
            Assert.Equal(new[]
            {
                new Ubytec.Language.Operations.RuntimeScopeStep(Ubytec.Language.Operations.RuntimeScopeChange.Leave, region),
                new Ubytec.Language.Operations.RuntimeScopeStep(Ubytec.Language.Operations.RuntimeScopeChange.Enter, region)
            }, steps);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedLoopCommitsFreshInstancesWithoutChargingScopeFuel(bool useContinue)
    {
        string transfer = useContinue ? "continue;" : "nop;";
        byte[] image = Image("t_int64 count 3;\nloop;\nt_int64 x 42;\nload x;\npop;\nload count;\ndec;\ndup;\nstore count;\nif;\n" +
            transfer + "\nelse;\nbreak;\nend;\nend;\npush 42;\nreturn;");
        var baseline = PortableTemporalScalarReference.Run(image, [0, 0], quantum: 1);
        var scoped = PortableTemporalScalarReference.Run(image, [0, 0], quantum: 3);
        var parallel = PortableTemporalScalarReference.Run(image, [0, 0], quantum: 3, parallel: true);
        Assert.Equal(new ulong?[] { 42, 42 }, scoped.Results.ToArray());
        Assert.Equal(scoped.SemanticState.Trace.ToArray(), parallel.SemanticState.Trace.ToArray());
        foreach (var context in scoped.Trace.GroupBy(e => e.Event.Id.Context.Ordinal))
        {
            var scopes = new Stack<ulong>();
            var iterations = new List<ulong>();
            ulong fuel = 0;
            foreach (var e in context)
            {
                if (e.Kind == PortableScalarBoundaryKind.ScopeEnter)
                {
                    Assert.Equal(fuel, e.Fuel);
                    ulong id = e.Event.Effect!.Value;
                    if (scopes.Count == 1) iterations.Add(id);
                    scopes.Push(id);
                }
                else if (e.Kind == PortableScalarBoundaryKind.ScopeLeave)
                {
                    Assert.Equal(fuel, e.Fuel);
                    Assert.Equal(scopes.Pop(), e.Event.Effect!.Value);
                }
                fuel = e.Fuel;
            }
            Assert.Empty(scopes);
            Assert.Equal(3, iterations.Count);
            Assert.Equal(3, iterations.Distinct().Count());
            Assert.Equal(baseline.Trace.Last(e => e.Event.Id.Context.Ordinal == context.Key).Fuel, fuel);
        }
    }

    [Fact]
    public void ScopedTrapRetiresAllScopesBeforeAborting()
    {
        var outcome = PortableTemporalScalarReference.Run(Image("loop;\nt_int64 x 42;\ntrap;\nend;"), [0]);
        Assert.Null(Assert.Single(outcome.Results));
        Assert.Equal(new[] { PortableScalarBoundaryKind.Trap, PortableScalarBoundaryKind.ScopeLeave,
            PortableScalarBoundaryKind.ScopeLeave, PortableScalarBoundaryKind.Abort, PortableScalarBoundaryKind.Terminate },
            outcome.Trace.TakeLast(5).Select(e => e.Kind));
        Assert.Equal(3UL, outcome.Trace[^1].Fuel);
    }

    [Fact]
    public void ScopePathReentryRetiresNestedRegionsInLifoOrder()
    {
        var steps = Ubytec.Language.Operations.RuntimeScopePath.Plan(
            new[] { -1, 2, 5 }, new[] { -1, 2 }, reenter: 2);
        Assert.Equal(new[]
        {
            new Ubytec.Language.Operations.RuntimeScopeStep(Ubytec.Language.Operations.RuntimeScopeChange.Leave, 5),
            new Ubytec.Language.Operations.RuntimeScopeStep(Ubytec.Language.Operations.RuntimeScopeChange.Leave, 2),
            new Ubytec.Language.Operations.RuntimeScopeStep(Ubytec.Language.Operations.RuntimeScopeChange.Enter, 2)
        }, steps);
    }

    [Fact]
    public void UnsupportedAndInvalidImagesFailClosed()
    {
        Assert.Equal(1UL, Assert.Single(PortableTemporalScalarReference.Run(Image("push 3;\npush 2;\nsub;\nreturn;"), [0]).Results));
        byte[] image = Image("push 1;\nreturn;");
        Assert.Throws<InvalidDataException>(() => PortableTemporalScalarReference.Run(image, [1]));
        Assert.Throws<InvalidDataException>(() => PortableTemporalScalarReference.Run(image[..^1], [0]));
        Assert.Throws<InvalidOperationException>(() => PortableTemporalScalarReference.Run(image, [0], maxEvents: 1));
    }

    private static object[] Normalize(PortableScalarOutcome outcome) => outcome.Trace.Select(e => (object)
        (e.Round, e.Kind, e.Event.CommitSequence, e.Event.LogicalTime, e.Event.Id.Context.Ordinal,
         e.Event.Id.Sequence, e.Fuel, e.Occurrence, e.Result)).ToArray();
}
