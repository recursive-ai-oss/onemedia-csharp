using System.Text;
using RecursiveAI.OneMedia.Remuxing;
using RecursiveAI.OneMedia.Tests.IsoBmffSupport;
using static RecursiveAI.OneMedia.Tests.Ebl;
using static RecursiveAI.OneMedia.Tests.IsoBmffSupport.Mp4Builder;

namespace RecursiveAI.OneMedia.Tests.Remuxing;

// The report of a remux says which colour facts and discard flags of the source arrive.
public class RemuxColourReportTests
{
    private static (RemuxReport Report, List<bool> Discards, VideoTrackInfo Video) Remux(byte[] input, string extension, RemuxFormat target)
    {
        string source = Path.Combine(Path.GetTempPath(), $"colour-{Guid.NewGuid():N}{extension}");
        string output = source + (target == RemuxFormat.Matroska ? ".out.mkv" : ".out.mp4");
        try
        {
            File.WriteAllBytes(source, input);
            RemuxReport report = Remuxer.Remux(source, output, target);
            using MediaFile after = Media.Open(output);
            List<bool> discards = [];
            while (after.Demuxer!.TryReadPacket(out PacketView p))
            {
                discards.Add((p.Info.Flags & PacketAttributes.Discard) != 0);
            }

            return (report, discards, after.Tracks[0].Video!.Value);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    private static byte[] Mp4(byte[] colourBox, (uint, int)[]? edits = null)
    {
        byte[] plain = DefaultVideoEntry();
        TrackSpec video = new() { SampleCount = 5, SampleEntries = Box("avc1", plain[8..], colourBox), Edits = edits ?? [] };
        return Build([video], true).ToArray([video]);
    }

    [Theory]
    [InlineData("nclx", false)]
    [InlineData("nclc", false)]
    [InlineData("prof", true)]
    public void AColourBoxIsReportedOnlyWhenMatroskaCannotStateIt(string type, bool lost)
    {
        byte[] colr = Box("colr", Encoding.ASCII.GetBytes(type), U16(9), U16(16), U16(9), type == "nclx" ? [0x80] : []);
        (RemuxReport report, _, VideoTrackInfo video) = Remux(Mp4(colr), ".mp4", RemuxFormat.Matroska);
        Assert.Equal(lost, report.Losses.Any(l => l.Subject.Contains("colr", StringComparison.Ordinal)));
        Assert.DoesNotContain(report.Losses, l => l.Subject == "colour");
        Assert.Equal(!lost, video.Color is { Primaries: 9, Transfer: 16, Matrix: 9 });
    }

    [Fact]
    public void FramesPastAnEditStayDiscardedInMatroska()
    {
        (_, List<bool> discards, _) = Remux(Mp4([], [(120, 40)]), ".mp4", RemuxFormat.Matroska);
        Assert.Equal([true, false, false, false, true], discards);
    }

    private static byte[] Mkv() => Ebl.Cat(
        El(0x1A45DFA3, S(0x4282, "matroska")),
        El(0x18538067,
            El(0x1549A966, U(0x2AD7B1, 1_000_000)),
            El(0x1654AE6B, El(0xAE, U(0xD7, 1), U(0x73C5, 1), U(0x83, 1), S(0x86, "V_VP9"),
                El(0xE0, U(0xB0, 64), U(0xBA, 48),
                    El(0x55B0, U(0x55B1, 9), U(0x55BA, 16), U(0x55BB, 9), U(0x55B9, 1), U(0x55BC, 1000), El(0x55D0, F64(0x55D9, 1000)))))),
            El(0x1F43B675, U(0xE7, 0), Bin(0xA3, [0x81, 0, 0, 0x80, 0x82, 0x49, 0x83, 0x42, 0x00, 0x03, 0xF0, 0x02, 0xF0, 0, 0, 0, 0]))));

    [Theory]
    [InlineData(RemuxFormat.Matroska, false)]
    [InlineData(RemuxFormat.Mp4, true)]
    public void MatroskaColourThatIsNotWrittenIsReported(RemuxFormat target, bool codesLost)
    {
        (RemuxReport report, _, VideoTrackInfo video) = Remux(Mkv(), ".mkv", target);
        RemuxLoss rest = Assert.Single(report.Losses, l => l.Subject == "colour-metadata");
        Assert.Contains("MaxCLL", rest.ToString(), StringComparison.Ordinal);
        Assert.Equal(codesLost, report.Losses.Any(l => l.Subject == "colour"));
        Assert.Equal(codesLost, video.Color is null);
    }
}
