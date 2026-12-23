using RecursiveAI.OneMedia.Codecs.Vpx;

namespace RecursiveAI.OneMedia.Tests;

public class ConfigurationFieldTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void AVpRecordWhoseInitializationDataRunsPastItIsRejected(byte size, bool parses)
    {
        byte[] record = [1, 0, 0, 0, 0, 31, 0x82, 1, 1, 1, 0, size];
        Assert.Equal(parses, VpCodecConfigurationRecord.TryParse(record, out _));
    }

    [Fact]
    public void TheOrderCountWidthIsZeroWhenTheStreamCarriesNone()
    {
        // A baseline sequence parameter set with pic_order_cnt_type 2 (H.264 §7.3.2.1.1).
        Assert.True(RecursiveAI.OneMedia.Codecs.H264.SequenceParameterSet.TryParse([0x67, 0x42, 0x00, 0x1E, 0xDA, 0x10, 0x99], out var sps));
        Assert.Equal((2, 0, 64, 64), (sps.PicOrderCntType, sps.Log2MaxPicOrderCntLsb, sps.Width, sps.Height));
    }
}
