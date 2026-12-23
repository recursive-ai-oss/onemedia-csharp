using RecursiveAI.OneMedia.Matroska;
using static RecursiveAI.OneMedia.Tests.Ebl;

namespace RecursiveAI.OneMedia.Tests;

public class MatroskaHeaderStrippingTests
{
    [Theory]
    [InlineData(2, new byte[] { 9, 2, 3 }, new byte[] { 5 })]
    [InlineData(3, new byte[] { 9, 2, 3 }, new byte[] { 9, 5 })]
    public void TheScopeSaysWhereAStrippedHeaderGoesBack(int scope, byte[] configuration, byte[] frame)
    {
        // RFC 9559 §5.1.4.1.31.3: scope bit 1 is the frames, bit 2 the private data.
        byte[] file = Cat(El(0x1A45DFA3, S(0x4282, "matroska")), El(0x18538067,
            El(0x1549A966, U(0x2AD7B1, 1_000_000)),
            El(0x1654AE6B, El(0xAE, U(0xD7, 1), U(0x73C5, 1), U(0x83, 1), S(0x86, "V_VP9"), Bin(0x63A2, [2, 3]), El(0xE0, U(0xB0, 64), U(0xBA, 48)),
                El(0x6D80, El(0x6240, U(0x5032, (ulong)scope), El(0x5034, U(0x4254, 3), Bin(0x4255, [9])))))),
            El(0x1F43B675, U(0xE7, 0), Bin(0xA3, [0x81, 0, 0, 0x80, 5]))));

        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        Assert.Equal(configuration, demuxer.Tracks[0].Configuration.Data.ToArray());
        Assert.True(demuxer.TryReadPacket(out PacketView packet));
        Assert.Equal(frame, packet.Data.ToArray());
    }
}
