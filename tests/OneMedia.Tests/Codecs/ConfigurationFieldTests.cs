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
}
