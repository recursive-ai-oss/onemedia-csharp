using System.Text;
using RecursiveAI.OneMedia.Remuxing;
using RecursiveAI.OneMedia.Tests.IsoBmffSupport;
using static RecursiveAI.OneMedia.Tests.IsoBmffSupport.Mp4Builder;

namespace RecursiveAI.OneMedia.Tests.Remuxing;

// A language that is more than a three-letter code survives an MP4 output, in "elng", with a three-letter code in the media header.
public class RemuxLanguageTests
{
    private static byte[] Mp4(string? tag)
    {
        TrackSpec video = new() { SampleCount = 3, ExtraMediaBoxes = tag is null ? [] : Full("elng", 0, 0, Encoding.ASCII.GetBytes(tag + "\0")) };
        return Build([video], true).ToArray([video]);
    }

    private static byte[] Mkv(string tag) => Ebl.Cat(
        Ebl.El(0x1A45DFA3, Ebl.S(0x4282, "matroska")),
        Ebl.El(0x18538067,
            Ebl.El(0x1549A966, Ebl.U(0x2AD7B1, 1_000_000)),
            Ebl.El(0x1654AE6B, Ebl.El(0xAE, Ebl.U(0xD7, 1), Ebl.U(0x73C5, 1), Ebl.U(0x83, 1), Ebl.S(0x86, "V_VP9"), Ebl.S(0x22B59D, tag),
                Ebl.El(0xE0, Ebl.U(0xB0, 64), Ebl.U(0xBA, 48)))),
            Ebl.El(0x1F43B675, Ebl.U(0xE7, 0), Ebl.Bin(0xA3, [0x81, 0, 0, 0x80, 0x82, 0x49, 0x83, 0x42, 0x00, 0x03, 0xF0, 0x02, 0xF0, 0, 0, 0, 0]))));

    // Remuxes and returns the report, the language read back, the media header's code and whether an "elng" box was written.
    private static (RemuxReport Report, string? Language, string Header, bool Extended) Remux(byte[] input, string extension, RemuxFormat target)
    {
        string source = Path.Combine(Path.GetTempPath(), $"language-{Guid.NewGuid():N}{extension}");
        string output = source + ".out.mp4";
        try
        {
            File.WriteAllBytes(source, input);
            RemuxReport report = Remuxer.Remux(source, output, target);
            byte[] written = File.ReadAllBytes(output);
            int at = written.AsSpan().IndexOf("mdhd"u8) + 4;
            int code = (written[at + 20] << 8) | written[at + 21]; // version 0: flags, two dates, timescale, duration
            string header = string.Create(3, code, (c, v) => { for (int i = 0; i < 3; i++) { c[i] = (char)(((v >> (10 - (5 * i))) & 31) + 0x60); } });
            using MediaFile after = Media.Open(output);
            return (report, after.Tracks[0].Language, header, written.AsSpan().IndexOf("elng"u8) >= 0);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    [Theory]
    [InlineData("pt-BR", "por", RemuxFormat.Mp4)]
    [InlineData("pt-BR", "por", RemuxFormat.FragmentedMp4)]
    [InlineData("zh-Hant", "zho", RemuxFormat.Mov)]
    [InlineData("yue-HK", "yue", RemuxFormat.Mp4)]
    [InlineData("x-klingon", "und", RemuxFormat.Mp4)]
    public void AnExtendedLanguageTagSurvives(string tag, string code, RemuxFormat target)
    {
        foreach ((byte[] input, string extension) in new[] { (Mp4(tag), ".mp4"), (Mkv(tag), ".mkv") })
        {
            if (extension == ".mkv" && target != RemuxFormat.Mp4)
            {
                continue;
            }

            (RemuxReport report, string? language, string header, bool extended) = Remux(input, extension, target);
            Assert.Equal(tag, language);
            Assert.Equal(code, header);
            Assert.True(extended);
            Assert.DoesNotContain(report.Changes, c => c.Contains("language", StringComparison.Ordinal));
            Assert.DoesNotContain(report.Losses, l => l.Subject == "language");
        }
    }

    [Fact]
    public void APlainThreeLetterLanguageGetsNoExtendedTag()
    {
        (_, string? language, string header, bool extended) = Remux(Mkv("por"), ".mkv", RemuxFormat.Mp4);
        Assert.Equal(("por", "por", false), (language, header, extended));
    }

    private static T RemuxAudio<T>(string tag, string extension, RemuxFormat target, Func<string, T> read)
    {
        // AAC LC, 44.1 kHz, stereo.
        byte[] esds = Full("esds", 0, 0, [3, 0x19, 0, 1, 0, 4, 0x11, 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 2, 0x12, 0x10, 6, 1, 2]);
        byte[] entry = Box("mp4a", new byte[6], U16(1), new byte[8], U16(2), U16(16), U16(0), U16(0), U32(44100u << 16), esds);
        TrackSpec audio = new() { Handler = "soun", SampleCount = 3, SampleEntries = entry, ExtraMediaBoxes = Full("elng", 0, 0, Encoding.ASCII.GetBytes(tag + "\0")) };
        string source = Path.Combine(Path.GetTempPath(), $"language-{Guid.NewGuid():N}.mp4");
        string output = source + extension;
        try
        {
            File.WriteAllBytes(source, Build([audio], true).ToArray([audio]));
            Remuxer.Remux(source, output, target);
            return read(output);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    [Fact]
    public void ATransportStreamGetsTheThreeLetterCode()
    {
        string? language = RemuxAudio("pt-BR", ".ts", RemuxFormat.MpegTs, output =>
        {
            using MediaFile after = Media.Open(output);
            return after.Tracks[0].Language;
        });
        Assert.Equal("por", language);
    }

    [Fact]
    public void MatroskaGetsTheThreeLetterCodeBesideTheTag()
    {
        (string? code, string? tag) = RemuxAudio("pt-BR", ".mkv", RemuxFormat.Matroska, output =>
        {
            using RecursiveAI.OneMedia.Matroska.MatroskaDemuxer after = RecursiveAI.OneMedia.Matroska.MatroskaDemuxer.Open(FileMediaSource.Open(output));
            return (after.Entries[0].Language, after.Entries[0].LanguageBcp47);
        });
        Assert.Equal(("por", "pt-BR"), (code, tag));
    }
}
