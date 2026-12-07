using System.Runtime.InteropServices;
using Xunit;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    [Fact]
    public void NativeFrameArenaReusesExactPayloadWithoutReusingIdentity()
    {
        var runtime = NativeRuntime.Value;
        ulong Invoke(string name, params ulong[] args) => runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        const int capacity = 4, payload = 40, cells = 6 + 5 * capacity + payload;
        nint buffer = Marshal.AllocHGlobal((cells + 2) * 8);
        nint storage = buffer + 8;
        try
        {
            Marshal.Copy(Enumerable.Repeat(123456L, cells + 2).ToArray(), 0, buffer, cells + 2);
            long[] Snapshot()
            {
                long[] result = new long[cells + 2];
                Marshal.Copy(buffer, result, 0, result.Length);
                return result;
            }
            ulong Push(ulong id, ulong fn, ulong h, ulong d) =>
                Invoke("TemporalTypedFrameArenaPush", Addr(storage), cells, id, fn, h, d);
            ulong Resolve(ulong level, ulong id, ulong fn) =>
                Invoke("TemporalTypedFrameArenaResolve", Addr(storage), cells, level, id, fn);
            ulong Pop(ulong id, ulong fn) => Invoke("TemporalTypedFrameArenaPop", Addr(storage), cells, id, fn);
            var prior = Snapshot();
            Assert.Equal(0UL, Invoke("TemporalTypedFrameArenaInit", Addr(storage), cells - 1, capacity, payload));
            Assert.Equal(prior, Snapshot());
            Assert.Equal((ulong)cells, Invoke("TemporalTypedFrameArenaCells", capacity, payload));
            Assert.Equal(1UL, Invoke("TemporalTypedFrameArenaInit", Addr(storage), cells, capacity, payload));
            Assert.Equal(1UL, Push(1, 0, 1, 0)); // 7 cells
            ulong parent = Resolve(1, 1, 0);
            Assert.Equal(Addr(storage + (6 + 5 * capacity) * 8), parent);
            Marshal.WriteInt64((nint)parent, 8, 77);
            Assert.Equal(1UL, Push(2, 1, 4, 1)); // 16 cells
            ulong child = Resolve(2, 2, 1);
            Assert.Equal(parent + 7 * 8, child);
            Assert.Equal(0UL, Resolve(2, 2, 0));
            Assert.Equal(0UL, Resolve(2, 1, 1));
            Marshal.WriteInt64((nint)child, 8, 123);
            prior = Snapshot();
            Assert.Equal(0UL, Pop(1, 0)); // not top
            Assert.Equal(0UL, Push(2, 1, 1, 0)); // no reused ordinal
            Assert.Equal(3UL, Push(3, 2, 64, 127)); // physical shortage
            Assert.Equal(prior, Snapshot());
            Assert.Equal(1UL, Pop(2, 1));
            Assert.Equal(0UL, Resolve(2, 2, 1));
            for (int i = 0; i < 16; ++i)
                Assert.Equal(0L, Marshal.ReadInt64((nint)child, i * 8));
            Assert.Equal(1UL, Push(3, 2, 0, 0));
            Assert.Equal(child, Resolve(2, 3, 2));
            Assert.Equal(77L, Marshal.ReadInt64((nint)parent, 8));
            Assert.Equal(1UL, Pop(3, 2));
            Assert.Equal(1UL, Pop(1, 0));
            Assert.Equal(0L, Marshal.ReadInt64(storage, 2 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(storage, 3 * 8));
            Assert.Equal(3L, Marshal.ReadInt64(storage, 5 * 8));
            prior = Snapshot();
            Assert.Equal(0UL, Push(3, 0, 0, 0));
            Assert.Equal(0UL, Pop(1, 0));
            Assert.Equal(prior, Snapshot());
            Assert.Equal(123456L, Marshal.ReadInt64(buffer));
            Assert.Equal(123456L, Marshal.ReadInt64(buffer, (cells + 1) * 8));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(64, 127)]
    public void NativeFrameArenaPreservesFullLogicalDepthAtBothGeometryExtremes(int height, int lexical)
    {
        var runtime = NativeRuntime.Value;
        ulong Invoke(string name, params ulong[] args) => runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        const int depth = 128;
        int stride = 2 * height + 5 + 3 * lexical;
        int payload = depth * stride, cells = 6 + 5 * depth + payload;
        nint storage = Marshal.AllocHGlobal((cells + 1) * 8);
        try
        {
            Marshal.WriteInt64(storage, cells * 8, 123456);
            Assert.Equal(1UL, Invoke("TemporalTypedFrameArenaInit", Addr(storage), (ulong)cells, depth, (ulong)payload));
            for (ulong id = 1; id <= depth; ++id)
            {
                Assert.Equal(1UL, Invoke("TemporalTypedFrameArenaPush", Addr(storage), (ulong)cells, id, 0, (ulong)height, (ulong)lexical));
                Assert.Equal(Addr(storage) + (ulong)((6 + 5 * depth) * 8) + (id - 1) * (ulong)(stride * 8),
                    Invoke("TemporalTypedFrameArenaResolve", Addr(storage), (ulong)cells, id, id, 0));
            }
            Assert.Equal(2UL, Invoke("TemporalTypedFrameArenaPush", Addr(storage), (ulong)cells, depth + 1, 0, (ulong)height, (ulong)lexical));
            Assert.Equal((long)payload, Marshal.ReadInt64(storage, 3 * 8));
            for (ulong id = depth; id > 0; --id)
                Assert.Equal(1UL, Invoke("TemporalTypedFrameArenaPop", Addr(storage), (ulong)cells, id, 0));
            Assert.Equal(0L, Marshal.ReadInt64(storage, 3 * 8));
            Assert.Equal((long)depth, Marshal.ReadInt64(storage, 5 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(storage, cells * 8));
        }
        finally { Marshal.FreeHGlobal(storage); }
    }
}
