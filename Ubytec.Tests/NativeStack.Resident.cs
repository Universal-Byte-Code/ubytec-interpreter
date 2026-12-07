using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

internal static partial class NativeStack
{
    // Drain stderr concurrently, enforce the deadline before waiting for EOF.
    private static void RunAssembler(ProcessStartInfo start)
    {
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        // The shared self-hosted resident image is much larger than
        // scalar fixtures. CI contention must not permanently poison its
        // Lazy instance after an arbitrary 30-second assembler deadline.
        // Keep a finite timeout below the test runner's hang deadline.
        const int timeoutSeconds = 120;
        if (!process.WaitForExit(timeoutSeconds * 1000))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            process.WaitForExit();
            throw new TimeoutException($"NASM did not finish within {timeoutSeconds} seconds. " +
                $"Arguments: {string.Join(" ", start.ArgumentList)}; stderr: {error.GetAwaiter().GetResult()}");
        }
        Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
    }

    /// <summary>Test-only closed native image with an index-derived entry table.
    /// No guest authority is conferred: arguments are trusted host-owned cells.
    /// Calls retain the UBC stack ABI; only immutable RX code is shared.
    /// A read lease prevents unmapping while a call is in flight.</summary>
    internal sealed unsafe class Resident : IDisposable
    {
        private readonly ReaderWriterLockSlim lifetime = new();
        private readonly nint executable;
        private readonly int size;
        private readonly Entry invoke;
        private readonly ulong[] offsets;
        private bool disposed;

        internal Resident(PortableX64Compilation compilation, bool minimalAssemblyOptimization = false)
            : this(Assemble(compilation, minimalAssemblyOptimization), compilation.FunctionLabels.Count)
        {
        }

        // Test-only build artifact. The existing verified lowering remains the
        // source of the bytes; mapping never grants guest-controlled authority.
        internal static byte[] Assemble(PortableX64Compilation compilation, bool minimalAssemblyOptimization = false,
            string? assembler = null)
        {
            ArgumentNullException.ThrowIfNull(compilation);
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
                !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
                throw new PlatformNotSupportedException("Native opcode tests require Windows/Linux x64.");
            if (compilation.ImportLabels.Count != 0)
                throw new InvalidDataException("A resident test image must be closed.");
            var asm = new StringBuilder("bits 64\nsection .text\n");
            asm.AppendLine("dq __ubytec_test_bridge - $$");
            foreach (string label in compilation.FunctionLabels)
                asm.AppendLine($"dq {label} - $$");
            asm.AppendLine("__ubytec_test_bridge:");
            asm.AppendLine("push rbp\npush rbx\npush rdi\npush rsi\npush r12\npush r13\npush r14\npush r15");
            asm.AppendLine(OperatingSystem.IsWindows() ? "push rcx" : "push rdi");
            int offset = OperatingSystem.IsWindows() ? 160 : 0;
            if (offset != 0)
            {
                asm.AppendLine("sub rsp, 160");
                for (int i = 6; i <= 15; ++i)
                    asm.AppendLine($"movdqu [rsp + {(i - 6) * 16}], xmm{i}");
            }
            // Descriptor: target, count, argument pointer, return bits, actual depth.
            // Push in source order, exactly as the previous generated test wrapper.
            asm.AppendLine($"mov rbp, rsp\nmov r10, [rbp + {offset}]");
            asm.AppendLine("""
                mov r11, [r10]
                mov rcx, [r10 + 8]
                mov rdx, [r10 + 16]
                test rcx, rcx
                jz .invoke
                .push:
                push qword [rdx]
                add rdx, 8
                dec rcx
                jnz .push
                .invoke:
                call r11
                """);
            asm.AppendLine($"mov r10, [rbp + {offset}]");
            asm.AppendLine("mov [r10 + 24], rax\nmov rax, rbp\nsub rax, rsp\nmov [r10 + 32], rax\nmov rsp, rbp");
            if (offset != 0)
            {
                for (int i = 6; i <= 15; ++i)
                    asm.AppendLine($"movdqu xmm{i}, [rsp + {(i - 6) * 16}]");
                asm.AppendLine("add rsp, 160");
            }
            asm.AppendLine("add rsp, 8\npop r15\npop r14\npop r13\npop r12\npop rsi\npop rdi\npop rbx\npop rbp\nret");
            asm.AppendLine(compilation.Assembly);
            string directory = Path.Combine(Path.GetTempPath(), "ubytec-resident-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            byte[] code;
            try
            {
                string source = Path.Combine(directory, "runtime.asm");
                string binary = Path.Combine(directory, "runtime.bin");
                File.WriteAllText(source, asm.ToString());
                var start = new ProcessStartInfo(assembler ?? Environment.GetEnvironmentVariable("UBYTEC_NASM") ?? "nasm")
                {
                    RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                };
                // The very large self-hosted test image needs correctness,
                // not size-minimal branch relaxation. Keep production and
                // other resident fixtures on the normal NASM default.
                if (minimalAssemblyOptimization) start.ArgumentList.Add("-O1");
                foreach (string arg in new[] { "-f", "bin", "-o", binary, source }) start.ArgumentList.Add(arg);
                Console.WriteLine($"resident-native-source: {new FileInfo(source).Length} bytes, NASM {(minimalAssemblyOptimization ? "-O1" : "default")}");
                var timer = Stopwatch.StartNew();
                RunAssembler(start);
                code = File.ReadAllBytes(binary);
                Console.WriteLine($"resident-native-assembly: {timer.Elapsed.TotalMilliseconds:F1} ms, {code.Length} bytes");
            }
            finally { Directory.Delete(directory, true); }
            return code;
        }

        internal Resident(byte[] code, int functionCount)
        {
            ArgumentNullException.ThrowIfNull(code);
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
                !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
                throw new PlatformNotSupportedException("Native opcode tests require Windows/Linux x64.");
            if (functionCount <= 0) throw new InvalidDataException("Missing resident functions.");
            size = code.Length;
            int header = checked((functionCount + 1) * 8);
            if (size <= header) throw new InvalidDataException("Truncated resident image.");
            ulong ReadOffset(int index)
            {
                ulong value = BinaryPrimitives.ReadUInt64LittleEndian(code.AsSpan(index * 8, 8));
                if (value < (ulong)header || value >= (ulong)size)
                    throw new InvalidDataException("Resident entry outside code extent.");
                return value;
            }
            ulong bridge = ReadOffset(0);
            offsets = Enumerable.Range(1, functionCount).Select(ReadOffset).ToArray();
            executable = Allocate(size);
            try
            {
                Marshal.Copy(code, 0, executable, size);
                Protect(executable, size);
                invoke = Marshal.GetDelegateForFunctionPointer<Entry>(executable + checked((int)bridge));
            }
            catch { Release(); throw; }
        }

        private void Release()
        {
            if (OperatingSystem.IsWindows()) Assert.True(VirtualFree(executable, 0, 0x8000));
            else Assert.Equal(0, munmap(executable, (nuint)size));
        }

        internal ulong Invoke(int index, ReadOnlySpan<ulong> arguments)
        {
            lifetime.EnterReadLock();
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if ((uint)index >= (uint)offsets.Length) throw new ArgumentOutOfRangeException(nameof(index));
                // Keep the host arguments pinned only for this synchronous invocation.
                fixed (ulong* args = arguments)
                {
                    ulong* descriptor = stackalloc ulong[5];
                    descriptor[0] = unchecked((ulong)(nuint)(executable + checked((int)offsets[index])));
                    descriptor[1] = (ulong)arguments.Length;
                    descriptor[2] = unchecked((ulong)(nuint)args);
                    descriptor[3] = 0;
                    descriptor[4] = ulong.MaxValue;
                    invoke((nint)descriptor);
                    Assert.Equal(checked((ulong)arguments.Length * 8), descriptor[4]);
                    return descriptor[3];
                }
            }
            finally { lifetime.ExitReadLock(); }
        }

        // Compatibility adapters for existing test fixtures; new callers use typed cells.
        internal ulong Invoke(int index, string[] arguments) =>
            Invoke(index, arguments.Select(ParseCell).ToArray().AsSpan());

        internal ulong Invoke(int index, long[] arguments) =>
            Invoke(index, arguments.Select(x => unchecked((ulong)x)).ToArray().AsSpan());

        private static ulong ParseCell(string text)
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return ulong.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (text.StartsWith("-", StringComparison.Ordinal))
                return unchecked((ulong)long.Parse(text, CultureInfo.InvariantCulture));
            return ulong.Parse(text, CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            lifetime.EnterWriteLock();
            try
            {
                if (disposed) return;
                disposed = true;
                Release();
            }
            finally { lifetime.ExitWriteLock(); }
        }
    }
}
