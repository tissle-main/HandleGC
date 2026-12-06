using HandleGC.UAS.Handles;

namespace HandleGC.Tests;

/// <summary>
/// Bit layout of the handle word: [RSFlag | GCLocked | UsageCount(15) | Address(47)]
/// </summary>
public sealed unsafe class HandleBitsTests
{
    [Fact]
    public void Masks_CoverWordWithoutOverlap()
    {
        ulong[] masks = [Handle.AddressMask, Handle.UsageCountMask, Handle.GCLockedMask, Handle.RSFlagMask];
        ulong union = 0;
        foreach(ulong mask in masks)
        {
            Assert.Equal(0UL, union & mask);
            union |= mask;
        }
        Assert.Equal(ulong.MaxValue, union);
        Assert.Equal(47, System.Numerics.BitOperations.PopCount(Handle.AddressMask));
        Assert.Equal(15, System.Numerics.BitOperations.PopCount(Handle.UsageCountMask));
        Assert.Equal(1UL << 63, Handle.RSFlagMask);
        Assert.Equal(1UL << 62, Handle.GCLockedMask);
    }

    [Fact]
    public void UsageCount_Bounds()
    {
        Assert.Equal(0x7FFFUL, Handle.MaxUsageCount);
        Assert.Equal(1UL << 47, Handle.UsageOne);

        ulong value = Handle.SetUsageCount(0, Handle.MaxUsageCount);
        Assert.Equal(Handle.MaxUsageCount, Handle.GetUsageCount(value));
        Assert.False(Handle.GetGCLocked(value) || Handle.GetRSFlag(value));
        Assert.Equal(0UL, (ulong)Handle.GetObjectAddress(value));

        //One more increment would carry into "GCLocked": that is why AcquireObject guards the maximum
        Assert.True(Handle.GetGCLocked(value + Handle.UsageOne));

        //Values above the field are cut
        Assert.Equal(0UL, Handle.GetUsageCount(Handle.SetUsageCount(0, Handle.MaxUsageCount + 1)));
    }

    [Fact]
    public void Setters_ChangeOnlyTheirField()
    {
        byte* address = (byte*)0x7FFF_FFFF_FFF0;
        ulong value = Handle.SetObjectAddress(0, address);
        value = Handle.SetUsageCount(value, 123);
        value = Handle.SetGCLocked(value, true);
        value = Handle.SetRSFlag(value, true);

        Assert.Equal((nint)address, (nint)Handle.GetObjectAddress(value));
        Assert.Equal(123UL, Handle.GetUsageCount(value));
        Assert.True(Handle.GetGCLocked(value));
        Assert.True(Handle.GetRSFlag(value));

        value = Handle.SetRSFlag(Handle.SetGCLocked(value, false), false);
        Assert.Equal(Handle.SetUsageCount(Handle.SetObjectAddress(0, address), 123), value);
    }

    [Fact]
    public void Address_HigherBitsAreCut()
    {
        //47-bit address: the upper bits of a pointer must not leak into the flags
        ulong value = Handle.SetObjectAddress(0, (byte*)ulong.MaxValue);
        Assert.Equal(Handle.AddressMask, value);
    }
}
