using RecursiveAI.OneMedia.Asf;

namespace RecursiveAI.OneMedia.Tests;

// Packets of different sizes are found by their stated lengths, and a read takes the largest one's worth: what runs past a packet must
// not be lost when the source cannot give it again.
public class AsfForwardPacketTests
{
    private static List<byte[]> Packets(AsfDemuxer demuxer)
    {
        using (demuxer)
        {
            List<byte[]> packets = [];
            while (demuxer.TryReadPacket(out PacketView p))
            {
                packets.Add(p.Data.ToArray());
            }

            Assert.Empty(demuxer.Defects);
            return packets;
        }
    }

    [Theory]
    [InlineData(4096u)]
    [InlineData(40000u)]
    [InlineData(65535u)]
    [InlineData(8u << 20)]
    public async Task PacketsOfDifferentSizesAllArriveFromAForwardOnlySource(uint largest)
    {
        AsfBuilder b = new() { VariablePackets = true };
        b.AddFileProperties(minPacket: 64, maxPacket: largest).AddAudioStream(1);
        byte[][] sent = [.. Enumerable.Range(0, 600).Select(i => Enumerable.Repeat((byte)i, 100 + (i * 7 % 300)).ToArray())];
        for (int i = 0; i < sent.Length; i++)
        {
            b.AddPacket(false, new AsfBuilder.Payload(1, true, (uint)i, 0, (uint)sent[i].Length, (uint)(1000 + i * 100), sent[i]));
        }

        byte[] file = b.Build();

        Assert.Equal(sent, Packets(AsfDemuxer.Open(new MemoryMediaSource(file))));
        Assert.Equal(sent, Packets(AsfDemuxer.Open(new StreamForwardSource(new MemoryStream(file)))));

        await using AsfAsyncDemuxer later = await AsfAsyncDemuxer.OpenAsync(new StreamForwardSource(new MemoryStream(file)));
        List<byte[]> read = [];
        while (await later.ReadPacketAsync())
        {
            read.Add(later.Current.Data.ToArray());
        }

        Assert.Equal(sent, read);
    }
}
