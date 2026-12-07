using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Xunit;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(4, 1)]
    [InlineData(8, 2)]
    [InlineData(64, 127)]
    public void NativeCompactFrameLayoutUsesExactCellsAndProtectsCanaries(int height, int depth)
    {
        var runtime = NativeRuntime.Value;
        ulong Invoke(string name, params ulong[] args) => runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        int cells = 2 * height + 5 + 3 * depth;
        nint frame = Marshal.AllocHGlobal((cells + 2) * 8), layout = Marshal.AllocHGlobal(6 * 8);
        try
        {
            long[] guard = Enumerable.Repeat(123456L, cells + 2).ToArray();
            Marshal.Copy(guard, 0, frame, guard.Length);
            Marshal.Copy(Enumerable.Repeat(123456L, 6).ToArray(), 0, layout, 6);
            Assert.Equal((ulong)cells, Invoke("TemporalTypedFrameCellsSized", (ulong)height, (ulong)depth));
            Assert.Equal(0UL, Invoke("TemporalTypedFrameCellsSized", 65, 0));
            Assert.Equal(0UL, Invoke("TemporalTypedFrameCellsSized", 0, 128));
            Assert.Equal(0UL, Invoke("TemporalTypedFrameLayout", (ulong)height, (ulong)depth, (ulong)(cells - 1), Addr(layout), 5));
            Assert.Equal(123456L, Marshal.ReadInt64(layout));
            Assert.Equal(1UL, Invoke("TemporalTypedFrameLayout", (ulong)height, (ulong)depth, (ulong)cells, Addr(layout), 5));
            long[] actual = new long[6];
            Marshal.Copy(layout, actual, 0, 6);
            int scopeOffset = 2 * (height + 1);
            Assert.Equal(new long[] { cells, 0, height + 1, scopeOffset, scopeOffset + 3 + 2 * depth, 123456 }, actual);
            Assert.Equal(0UL, Invoke("TemporalTypedFrameInitSized", Addr(frame + 8), (ulong)(cells - 1), (ulong)height, (ulong)depth, 42));
            long[] current = new long[cells + 2];
            Marshal.Copy(frame, current, 0, current.Length);
            Assert.Equal(guard, current);
            Assert.Equal(1UL, Invoke("TemporalTypedFrameInitSized", Addr(frame + 8), (ulong)cells, (ulong)height, (ulong)depth, 42));
            Marshal.Copy(frame, current, 0, current.Length);
            long[] expected = new long[cells + 2];
            expected[0] = expected[^1] = 123456;
            expected[1 + scopeOffset] = 42;
            Assert.Equal(expected, current);
            if (height == 64 && depth == 127)
                Assert.Equal(Invoke("TemporalTypedOperandCells", 1), (ulong)cells);
        }
        finally { Marshal.FreeHGlobal(layout); Marshal.FreeHGlobal(frame); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(127)]
    public void NativeCompactScopePreservesBlockMarksRetirementAndIterationIdentity(int capacity)
    {
        var runtime = NativeRuntime.Value;
        int cells = 3 + 3 * capacity;
        nint bytes = Marshal.AllocHGlobal(64), function = Marshal.AllocHGlobal(8 * 8),
            scope = Marshal.AllocHGlobal((cells + 1) * 8), arena = Marshal.AllocHGlobal(28 * 8),
            keys = Marshal.AllocHGlobal(2 * 8), values = Marshal.AllocHGlobal(2 * 8);
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) => runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        ulong Transition(int from, int to, int? bound = null) => Invoke("TemporalTypedScopeTransitionSized",
            Addr(bytes), Addr(function), (ulong)from, (ulong)to, Addr(scope), Addr(arena), 1, 1, (ulong)(bound ?? capacity));
        ulong Resolve(ulong region) => Invoke("TemporalTypedScopeResolveSized", Addr(scope), 1, region, (ulong)capacity);
        ulong Mark(int index) => Invoke("TemporalTypedBlockMarkSized", Addr(scope), (ulong)index, (ulong)capacity);
        ulong SetMark(int index, ulong mark) => Invoke("TemporalTypedBlockSetMarkSized", Addr(scope), (ulong)index, (ulong)capacity, mark);
        ulong Floor() => Invoke("TemporalTypedBlockFloorSized", Addr(scope), (ulong)capacity);
        ulong Create(ulong region, ulong binding) => Invoke("TemporalTypedIndividualCreate", Addr(arena), 1, 1, region, binding, 11, 42);
        ulong Binding(ulong region, ulong binding) => Invoke("TemporalTypedIndividualBinding", Addr(arena), 1, 1, region, binding);
        try
        {
            // Same structurally admitted path shape as the fixed-scope
            // retirement fixture. One iteration and one nested region.
            byte[] evidence = new byte[64];
            // Void BLOCK header, no inputs (legacy untyped block).
            evidence[0] = 2; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(1), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(8), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(16), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(20), 1);
            evidence[25] = 1; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(26), 1);
            evidence[30] = 2; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(31), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(35), 2);
            evidence[39] = 1; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(40), 1);
            Marshal.Copy(evidence, 0, bytes, evidence.Length);
            Marshal.Copy(new long[] { 0, 2, 0, 0, 5, 0, 8, 45 }, 0, function, 8);
            Marshal.Copy(new long[cells], 0, scope, cells);
            Marshal.WriteInt64(scope, 1);
            Marshal.WriteInt64(scope, cells * 8, 123456);
            Assert.Equal(1UL, Invoke("TemporalTypedIndividualInit", Addr(arena), 28, 1, 4));
            Assert.Equal(1UL, Create(0, 0));
            Assert.Equal(0UL, Transition(0, 1, 0)); // insufficient bound, no mutation
            Assert.Equal(0L, Marshal.ReadInt64(scope, 8));
            Assert.Equal(1UL, Transition(0, 1));
            Assert.Equal(2UL, Resolve(1));
            Assert.Equal(2UL, Create(1, 1));
            Assert.Equal(1UL, SetMark(0, 130)); // protected prefix 1
            Assert.Equal(130UL, Mark(0));
            Assert.Equal(1UL, Floor());
            Assert.Equal(1UL, Invoke("TemporalTypedBlockCompleteSized", Addr(bytes), 0, 0,
                Addr(scope), Addr(keys), Addr(values), 1, 0, (ulong)capacity));
            Assert.Equal(0UL, Invoke("TemporalTypedBlockCompleteSized", Addr(bytes), 0, 0,
                Addr(scope), Addr(keys), Addr(values), 0, 0, (ulong)capacity));
            Assert.Equal(0UL, SetMark(capacity, 130));
            Assert.Equal(0UL, SetMark(1, 130)); // inactive region
            Assert.Equal(0UL, Transition(1, 2, 1));
            Assert.Equal(2UL, Resolve(1));
            Assert.Equal(130UL, Mark(0));
            Assert.Equal(1UL, Transition(1, 2));
            Assert.Equal(3UL, Resolve(2));
            Assert.Equal(3UL, Create(2, 2));
            Assert.Equal(1UL, SetMark(1, 131));
            Assert.Equal(2UL, Floor());
            Assert.Equal(1UL, Transition(2, 1));
            Assert.Equal(0UL, Binding(1, 1));
            Assert.Equal(0UL, Binding(2, 2));
            Assert.Equal(4UL, Resolve(1));
            Assert.Equal(0UL, Mark(0));
            Assert.Equal(0UL, Floor());
            Assert.Equal(4UL, Create(3, 1));
            Assert.Equal(1UL, Transition(1, 4));
            Assert.Equal(0UL, Binding(3, 1));
            Assert.Equal(1UL, Binding(0, 0));
            Assert.Equal(0UL, Resolve(1));
            Assert.Equal(123456L, Marshal.ReadInt64(scope, cells * 8));
        }
        finally
        {
            Marshal.FreeHGlobal(values); Marshal.FreeHGlobal(keys); Marshal.FreeHGlobal(arena);
            Marshal.FreeHGlobal(scope); Marshal.FreeHGlobal(function); Marshal.FreeHGlobal(bytes);
        }
    }
}
