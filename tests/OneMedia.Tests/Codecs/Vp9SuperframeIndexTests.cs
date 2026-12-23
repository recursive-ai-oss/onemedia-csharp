using RecursiveAI.OneMedia.Codecs.Vpx;

namespace RecursiveAI.OneMedia.Tests.Codecs;

public class Vp9SuperframeIndexTests
{
    [Theory]
    [InlineData("0102030405C903000200C9", true, false)] // two frames
    [InlineData("010203", false, false)] // no index
    [InlineData("01020304C1", false, false)] // a last byte that looks like a marker
    [InlineData("C001C0", false, true)] // nothing before the index
    [InlineData("01C002C0", false, true)] // a size past the index
    [InlineData("01C10001C1", false, true)] // an empty frame
    [InlineData("01D8FFFFFFFFD8", false, true)] // a size of 4 GiB
    public void ADamagedIndexIsToldFromNone(string hex, bool found, bool damaged)
    {
        Span<int> sizes = stackalloc int[Vp9Superframe.MaxFrames];
        Assert.Equal(found, Vp9Superframe.TryRead(Convert.FromHexString(hex), sizes, out int frames, out bool broken));
        Assert.Equal(damaged, broken);
        Assert.Equal(found ? 2 : 1, frames);
    }
}
