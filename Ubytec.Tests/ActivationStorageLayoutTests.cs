using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class ActivationStorageLayoutTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 16)]
    [InlineData(2, 16)]
    [InlineData(3, 32)]
    [InlineData(17, 144)]
    public void ScalarFramesPreserveLegacyOffsets(int cells, int frameSize)
    {
        var storage = new ActivationStorageLayout();
        for (int index = 0; index < cells; index++)
        {
            Assert.Equal(-8 * (index + 1), storage.ReserveCell());
            Assert.Equal(-8 * (index + 1), ActivationStorageLayout.CellOffset(index));
        }
        Assert.Equal(cells * 8, storage.UsedBytes);
        Assert.Equal(frameSize, storage.FrameSize);
    }

    [Fact]
    public void ArgumentOrderRemainsUnchanged()
    {
        Assert.Equal(32, ActivationStorageLayout.ArgumentOffset(3, 0));
        Assert.Equal(24, ActivationStorageLayout.ArgumentOffset(3, 1));
        Assert.Equal(16, ActivationStorageLayout.ArgumentOffset(3, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ActivationStorageLayout.ArgumentOffset(3, 3));
    }

    [Fact]
    public void InlineRegionsAndCellsDoNotOverlap()
    {
        var storage = new ActivationStorageLayout();
        Assert.Equal(-8, storage.ReserveCell());
        var wide = StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt128), 16);
        Assert.Equal(-32, storage.ReserveRegion(wide));
        var bytes = StaticStorageLayout.ArrayOf(
            StaticStorageLayout.Scalar(new UType(PrimitiveType.Byte), 8), 3);
        Assert.Equal(-35, storage.ReserveRegion(bytes));
        Assert.Equal(-48, storage.ReserveCell());
        Assert.Equal(48, storage.FrameSize);
    }

    [Fact]
    public void FailedReservationDoesNotChangeStorage()
    {
        var storage = new ActivationStorageLayout();
        storage.ReserveCell();
        var huge = StaticStorageLayout.ArrayOf(
            StaticStorageLayout.Scalar(new UType(PrimitiveType.Byte), 8), int.MaxValue);
        Assert.Throws<OverflowException>(() => storage.ReserveRegion(huge));
        Assert.Equal(8, storage.UsedBytes);
        Assert.Equal(16, storage.FrameSize);
    }
}
