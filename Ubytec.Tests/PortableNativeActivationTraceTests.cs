using System.Diagnostics;
using Ubytec.Language.AST;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Tests;

public sealed class PortableNativeActivationTraceTests
{
    private static byte[] Image(bool fault = false)
    {
        string leaf = fault ? "trap;" : "push 7;\nreturn;";
        var source = SourceCompiler.Compile($$"""
            module (name:"activation-trace", version:"0.1", author:"Ubytec")
            {
                func Recur(t_int64 n) -> t_int64
                {
                    if @n <= 0;
                        {{leaf}}
                    end;
                    load n;
                    dec;
                    call Recur;
                    return;
                }
            }
            """, emitProcessEntryPoint: false);
        return PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObserveRecursiveInvocationsAndDistinguishAborts(bool fault)
    {
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            != System.Runtime.InteropServices.Architecture.X64) return;
        byte[] bytes = Image(fault);
        var native = PortableX64Backend.CompileWithProvenance(bytes, traceActivations: true);
        Assert.Equal(2, native.ActivationMarkers.Count);
        Assert.NotEmpty(native.ScopeMarkers);
        Assert.Empty(PortableX64Backend.CompileWithProvenance(bytes).ActivationMarkers);
        Assert.Empty(PortableX64Backend.CompileWithProvenance(bytes).ScopeMarkers);
        string dir = Path.Combine(Path.GetTempPath(), "ubytec-activation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string asm = Path.Combine(dir, "test.asm"), obj = Path.Combine(dir, "test.o");
            string exe = Path.Combine(dir, "test"), observer = Path.Combine(dir, "observer");
            File.WriteAllText(asm, native.Compilation.Assembly +
                $"\nsection .text\nglobal _start\n_start:\n  push 2\n  call {native.Compilation.GetFunctionLabel(0)}\n  add rsp, 8\n  mov edi, eax\n  mov eax, 60\n  syscall\n");
            Run("gcc", dir, "-std=c11", "-Wall", "-Wextra", "-Werror", "-O2",
                Path.Combine(AppContext.BaseDirectory, "observe_native_fault.c"), "-o", observer);
            Run(Environment.GetEnvironmentVariable("UBYTEC_NASM") ?? "nasm", dir, "-f", "elf64", "-o", obj, asm);
            Run("ld", dir, "-o", exe, obj);
            byte[] elf = File.ReadAllBytes(exe);
            var map = PortableElfProvenance.Resolve(elf, native);
            string observations = Run(observer, dir, "--activations", exe);
            Assert.Equal(elf, File.ReadAllBytes(exe));
            var trace = PortableNativeActivationTrace.Consume(bytes, PortableExecutionProfile.DirectOnly, map, elf, observations);
            var events = trace.Events;
            Assert.All(events, e => Assert.Equal(PortableEventDomain.Diagnostic, e.Domain));
            Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (ulong)i), events.Select(e => e.CommitSequence));
            Assert.Equal(events.Select(e => e.CommitSequence), events.Select(e => e.LogicalTime));
            Assert.Equal(events.Select(e => e.CommitSequence), events.Select(e => e.Id.Sequence));
            var entries = events.Where(e => e.Lifecycle?.Kind == PortableLifecycleKind.Enter)
                .Select(e => e.Lifecycle!.Value).ToArray();
            var live = new Stack<PortableScopeInstanceId>();
            var entered = new List<PortableScopeInstanceId>();
            foreach (var e in events)
            {
                if (e.Scope is { } scope)
                {
                    if (scope.Enter) { entered.Add(scope.Scope); live.Push(scope.Scope); }
                    else Assert.Equal(live.Pop(), scope.Scope);
                }
                if (e.Lifecycle is { } lifecycle && lifecycle.Kind != PortableLifecycleKind.Enter)
                    Assert.DoesNotContain(live, scope => scope.Activation == lifecycle.Activation);
            }
            Assert.Empty(live);
            Assert.Equal(entered.Count, entered.Distinct().Count());
            Assert.Equal(3, events.Count(e => e.Scope is { Enter: true, Region: -1 }));
            Assert.All(entries, e => Assert.Equal(PortableLifecycleKind.Enter, e.Kind));
            Assert.Equal(new ulong[] { 1, 2, 3 }, entries.Select(e => e.Activation.Ordinal));
            Assert.All(entries, e => Assert.Equal(0U, e.FunctionIndex));
            if (fault)
            {
                Assert.Null(trace.ExitCode);
                var observed = Assert.Single(events, e => e.Fault is not null).Fault!.Value;
                Assert.Equal(entries[2].Activation, observed.Activation);
                Assert.Equal(PortableFaultCategory.IntentionalTrap, observed.Category);
                Assert.Equal(PortableTrapKind.ExplicitTrap, observed.Attribution!.Value.TrapKind);
            }
            else
                Assert.Equal(7, trace.ExitCode);
            var closed = events.Where(e => e.Lifecycle is { Kind: not PortableLifecycleKind.Enter })
                .Select(e => e.Lifecycle!.Value).ToArray();
            Assert.Equal(new ulong[] { 3, 2, 1 }, closed.Select(e => e.Activation.Ordinal));
            Assert.All(closed, e => Assert.Equal(fault ? PortableLifecycleKind.Abort : PortableLifecycleKind.Leave, e.Kind));

            // Missing terminal, unknown marker, conflicting stack and trailing data fail closed.
            string[] lines = observations.TrimEnd().Split('\n');
            Assert.Throws<InvalidDataException>(() => PortableNativeActivationTrace.Consume(bytes,
                PortableExecutionProfile.DirectOnly, map, elf, string.Join("\n", lines[..^1])));
            Assert.Throws<InvalidDataException>(() => PortableNativeActivationTrace.Consume(bytes,
                PortableExecutionProfile.DirectOnly, map, elf, observations + "{\"kind\":\"exit\",\"code\":0}\n"));
            Assert.Throws<InvalidDataException>(() => PortableNativeActivationTrace.Consume(bytes,
                PortableExecutionProfile.DirectOnly, map, elf, "{\"kind\":\"activation\",\"image_offset\":0,\"rsp\":100}\n"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void NativeLoopMarkersCreateFreshScopeForEveryIteration()
    {
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            != System.Runtime.InteropServices.Architecture.X64) return;
        var source = SourceCompiler.Compile("""
            module (name:"native-loop-scope", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    t_int64 count 3;
                    loop;
                        t_int64 x 42;
                        load x;
                        pop;
                        load count;
                        dec;
                        dup;
                        store count;
                        if;
                            continue;
                        end;
                        break;
                    end;
                    push 7;
                    return;
                }
            }
            """, emitProcessEntryPoint: false);
        byte[] bytes = PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
        var native = PortableX64Backend.CompileWithProvenance(bytes, traceActivations: true);
        int region = Assert.Single(native.ScopeMarkers, m => m.Reenter.HasValue).Reenter!.Value;
        string dir = Path.Combine(Path.GetTempPath(), "ubytec-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string asm = Path.Combine(dir, "test.asm"), obj = Path.Combine(dir, "test.o");
            string exe = Path.Combine(dir, "test"), observer = Path.Combine(dir, "observer");
            File.WriteAllText(asm, native.Compilation.Assembly +
                $"\nsection .text\nglobal _start\n_start:\n  call {native.Compilation.GetFunctionLabel(0)}\n  mov edi, eax\n  mov eax, 60\n  syscall\n");
            Run("gcc", dir, "-std=c11", "-Wall", "-Wextra", "-Werror", "-O2",
                Path.Combine(AppContext.BaseDirectory, "observe_native_fault.c"), "-o", observer);
            Run(Environment.GetEnvironmentVariable("UBYTEC_NASM") ?? "nasm", dir, "-f", "elf64", "-o", obj, asm);
            Run("ld", dir, "-o", exe, obj);
            byte[] elf = File.ReadAllBytes(exe);
            var map = PortableElfProvenance.Resolve(elf, native);
            var trace = PortableNativeActivationTrace.Consume(bytes, PortableExecutionProfile.DirectOnly,
                map, elf, Run(observer, dir, "--activations", exe));
            Assert.Equal(7, trace.ExitCode);
            var iterations = trace.Events.Where(e => e.Scope?.Region == region).Select(e => e.Scope!.Value).ToArray();
            Assert.Equal(new[] { true, false, true, false, true, false }, iterations.Select(e => e.Enter));
            Assert.Equal(3, iterations.Select(e => e.Scope).Distinct().Count());
            for (int i = 0; i < iterations.Length; i += 2)
                Assert.Equal(iterations[i].Scope, iterations[i + 1].Scope);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("push 1;\nswitch 7;\nbranch 1;\nloop;\nbreak 7;\nend;\nend;\nend;\npush 42;\nreturn;", 42, false)]
    [InlineData("t_int64 n 3;\nloop;\nload n;\ndec;\ndup;\nstore n;\nif;\nloop;\ncontinue;\nend;\nend;\nbreak;\nend;\npush 42;\nreturn;", 42, true)]
    [InlineData("push 2;\nswitch;\nbranch 2;\npush 3;\nswitch;\nbranch 1;\npush 7;\nend;\ndefault;\npush 42;\nend;\nend;\ndefault;\npush 99;\nend;\nreturn;", 42, false)]
    [InlineData("push 9;\nswitch;\nbranch 2;\npush 7;\nend;\ndefault;\npush 1;\nswitch;\nbranch 1;\npush 42;\nend;\ndefault;\npush 99;\nend;\nend;\nreturn;", 42, false)]
    [InlineData("push 42;\npush 9;\nswitch;\nbranch 1;\nnop;\nend;\nend;\nreturn;", 42, false)]
    [InlineData("default;\nreturn;", 1, false)]
    [InlineData("t_int64 n 3;\nwhile @n > 0;\nload n;\ndec;\nstore n;\ncontinue;\nend;\npush 42;\nreturn;", 42, false)]
    [InlineData("t_int64 n 0;\nwhile @n > 0;\ntrap;\nend;\npush 42;\nreturn;", 42, false)]
    public void NativeControlEdgesMatchManagedScopeLifetimes(string body, int result, bool outerContinue)
    {
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            != System.Runtime.InteropServices.Architecture.X64) return;
        var source = SourceCompiler.Compile($$"""
            module (name:"scope-edges", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    {{body}}
                }
            }
            """, emitProcessEntryPoint: false);
        byte[] bytes = PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
        if (outerContinue)
        {
            // The wire encodes target ordinals, not source label names.
            var module = PortableBinaryCodec.Decode(bytes);
            var executable = module.Executable!;
            var functions = executable.Functions.ToArray();
            Assert.Single(functions[0].Instructions.OfType<PortableControlTransferInstruction>(), i => i.Operation == CONTINUE.OP);
            functions[0] = functions[0] with
            {
                Instructions = functions[0].Instructions.Select(i =>
                    i is PortableControlTransferInstruction { Operation: CONTINUE.OP } transfer
                        ? transfer with { TargetOrdinal = 1 } : i).ToArray()
            };
            bytes = PortableBinaryCodec.Encode(module with { Executable = executable with { Functions = functions } });
        }

        var managed = PortableTemporalScalarReference.Run(bytes, [0], quantum: 2, maxEvents: 512);
        Assert.Equal((ulong)result, Assert.Single(managed.Results));
        var native = PortableX64Backend.CompileWithProvenance(bytes, traceActivations: true);
        string dir = Path.Combine(Path.GetTempPath(), "ubytec-control-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string asm = Path.Combine(dir, "test.asm"), obj = Path.Combine(dir, "test.o");
            string exe = Path.Combine(dir, "test"), observer = Path.Combine(dir, "observer");
            File.WriteAllText(asm, native.Compilation.Assembly +
                $"\nsection .text\nglobal _start\n_start:\n  call {native.Compilation.GetFunctionLabel(0)}\n  mov edi, eax\n  mov eax, 60\n  syscall\n");
            Run("gcc", dir, "-std=c11", "-Wall", "-Wextra", "-Werror", "-O2",
                Path.Combine(AppContext.BaseDirectory, "observe_native_fault.c"), "-o", observer);
            Run(Environment.GetEnvironmentVariable("UBYTEC_NASM") ?? "nasm", dir, "-f", "elf64", "-o", obj, asm);
            Run("ld", dir, "-o", exe, obj);
            byte[] elf = File.ReadAllBytes(exe);
            var map = PortableElfProvenance.Resolve(elf, native);
            var trace = PortableNativeActivationTrace.Consume(bytes, PortableExecutionProfile.DirectOnly,
                map, elf, Run(observer, dir, "--activations", exe));
            Assert.Equal(result, trace.ExitCode);
            // Compare only lifetime order and replay-local identity. Diagnostic
            // clocks and semantic scheduling rounds are deliberately distinct.
            var expected = managed.Trace.Where(e => e.Kind is PortableScalarBoundaryKind.ScopeEnter or PortableScalarBoundaryKind.ScopeLeave)
                .Select(e => (e.Kind == PortableScalarBoundaryKind.ScopeEnter, e.Event.Effect!.Auxiliary, e.Event.Effect.Value));
            var actual = trace.Events.Where(e => e.Scope.HasValue).Select(e =>
                (e.Scope!.Value.Enter, e.Scope.Value.Activation.Ordinal, e.Scope.Value.Scope.Ordinal));
            Assert.Equal(expected.ToArray(), actual.ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void PublicationRequiresContinuousLocalSequenceAndCommittedDependency()
    {
        var identity = new PortableRuntimeIdentity();
        var instance = identity.Load(Image(), PortableExecutionProfile.DirectOnly);
        var a = identity.CreateContext();
        var b = identity.CreateContext();
        var first = identity.EnterObserved(a, instance, 0);
        var second = identity.EnterObserved(b, instance, 0);
        var third = identity.CloseObserved(first.Activation);
        var publisher = new PortableEventPublication(identity.Session);
        Assert.Throws<InvalidDataException>(() => publisher.Publish(third));
        Assert.Throws<InvalidDataException>(() => publisher.Publish(second, first.Id));
        Assert.Empty(publisher.Events);
        Assert.Equal(1UL, publisher.Publish(first).LogicalTime);
        Assert.Equal(2UL, publisher.Publish(second, first.Id).LogicalTime);
        var final = publisher.Publish(third, second.Id);
        Assert.Equal(3UL, final.LogicalTime);
        Assert.Equal(3UL, final.CommitSequence);
        Assert.Throws<InvalidDataException>(() => publisher.Publish(first));
        Assert.Throws<InvalidDataException>(() => new PortableEventPublication(Guid.NewGuid()).Publish(first));
        Assert.Equal(3, publisher.Events.Count);
        var semantic = new PortableEventPublication(identity.Session, domain: PortableEventDomain.Semantic);
        Assert.Throws<InvalidDataException>(() => semantic.Publish(first));
        Assert.Empty(semantic.Events);
    }

    private static string Run(string executable, string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(executable);
        }
        string output = stdout.GetAwaiter().GetResult(), error = stderr.GetAwaiter().GetResult();
        Assert.True(process.ExitCode == 0, $"{executable}: {process.ExitCode}: {error}\n{output}");
        return output;
    }
}
