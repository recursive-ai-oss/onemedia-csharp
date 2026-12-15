# OneMedia

[Website](https://recursiveai.org/onemedia/) · [Docs](https://recursiveai.org/onemedia/docs/) · [Cookbook](https://recursiveai.org/onemedia/cookbook/)

**Media files in .NET without ffmpeg: read, remux, trim, tag, repair and package MP4/MOV, Matroska/WebM, MPEG-TS, AVI, ASF, Ogg, FLAC, MP3, WAV and more in pure managed code.** Containers, metadata and subtitles; no decoding. Every edit copies the audio and video bytes unchanged, reads only the bytes it needs, and runs anywhere .NET 10 does, NativeAOT and browser WebAssembly included. (OneMedia is unaffiliated with other products or companies named OneMedia.)

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OneMedia.svg)](https://www.nuget.org/packages/RecursiveAI.OneMedia)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

```csharp
using RecursiveAI.OneMedia;

using (var media = Media.Open("clip.mov"))
{
    Console.WriteLine($"{media.Duration} {media.Video?.Codec} {media.Video?.Width}x{media.Video?.Height} {media.Audio?.Codec}");
    Console.WriteLine($"recorded {media.CaptureTime}");                // every source it found is in media.CaptureTime.Candidates
    media.Tags.Title = "Harbour, morning";
    media.SaveAs("titled.mov");                                        // only the tags change
}

Media.Remux("clip.mov", "clip.mkv");                                   // new container, no re-encoding
Media.Trim("clip.mov", "first-5s.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(5));
Media.StripLocation("clip.mov", "shareable.mov");                      // GPS removed, everything else kept
Media.PackageHls("clip.mov", "hls");                                   // segments and playlists for streaming
```

The `onemedia` command-line tool does the same from a shell: `onemedia info clip.mov`, `onemedia strip`, `onemedia repair`, `onemedia subs`.

## Bytes read to open a large file

Reading tracks, duration, tags and capture facts from one file, local reads:

| File | OneMedia | ffprobe | MediaInfo | ExifTool |
|---|---:|---:|---:|---:|
| 4.38 GB MP4, index at the end | 166 KB | 1.7 MB | 23.6 MB | 1.1 MB |
| 4.45 GB Matroska | 70 KB | 4.9 MB | 72.2 MB | 80 KB |
| 2.33 GB WMV | 37 KB | 5.1 MB | 3.2 MB | 41 KB |
| 2.37 GB MPEG transport stream | 1.6 MB | 5.5 MB | 17.4 MB | 509 KB |

That is what makes probing files over HTTP range requests or from cloud storage cheap. Against the fastest managed .NET library for each task (SharpMP4, TagLib#, ATL.NET, MetadataExtractor, NEbml), OneMedia takes 0.39 times their time on the geometric mean over 91 files and workloads (Ryzen 9 7950X3D; 0.40 on an Apple M2): MP4 demux about 10 times faster, Matroska demux nearly 4 times, ID3 and FLAC tag writes 3 times. Its slowest row is SRT parsing at 100,000 cues, at 1.16 times the fastest other library's time. [Every format, every check and the full speed tables →](docs/support.md)

## Why OneMedia

- **No ffmpeg to ship.** One NuGet package with no native code and no dependency beyond .NET, where FFMpegCore needs ffmpeg binaries on every machine and MediaInfo a native library.
- **Checked against the reference tools.** Packets equal ffprobe's on 962 files (public sample collections and generated files, across every container read) with no unexplained difference; tags and capture facts agree with ExifTool and MediaInfo, including on 193 freely licensed recordings from phones, action cameras, drones and camcorders.
- **Edits that keep your file.** Tag edits, remux, trim and faststart copy the media bytes unchanged, save to a new file or replace atomically, and return a report of anything dropped or refused.
- **When, where and on what it was recorded.** `CaptureTime`, `Location` and `Device` gather every date, GPS position and camera name the file holds, keep each with its source and time-zone certainty, and pick the best by a documented rule. GPS and motion tracks from GoPro, DJI, Android and iPhone recordings come out as typed samples.
- **More than tags.** Make files playable in a chosen browser, repair files with a damaged index and rebuild recordings cut off by a crash or a full card, package HLS and DASH, strip location and device identifiers, and read, convert and extract subtitles and captions (SRT, WebVTT, ASS, TTML, CEA-608/708, teletext, PGS, VobSub).

No decoding: audio tracks decode through [OneAudio](https://github.com/recursive-ai-oss/oneaudio-csharp) with the `RecursiveAI.OneMedia.Audio` adapter. Each area's limits are stated in [docs/support.md](docs/support.md).

## Install

```
dotnet add package RecursiveAI.OneMedia
dotnet add package RecursiveAI.OneMedia.Audio      # optional: decode audio tracks with OneAudio
dotnet tool install -g RecursiveAI.OneMedia.Tool   # optional: the onemedia command-line tool
```

Targets .NET 10.

## Where to go

- **Coming from another tool:** [FFMpegCore, ffprobe and ffmpeg](docs/migration/ffmpeg-ffprobe.md), [TagLib#](docs/migration/taglib-sharp.md), [ATL.NET](docs/migration/atl-net.md), [MetadataExtractor](docs/migration/metadataextractor.md), [MediaInfo](docs/migration/mediainfo.md), [ExifTool](docs/migration/exiftool.md).
- **What it supports and how each claim was checked:** [docs/support.md](docs/support.md), with a page per format and operation linked from it.
- **Topics:** [tags](docs/tags.md), [capture facts](docs/facts.md), [telemetry](docs/telemetry.md), [remux](docs/remux.md), [trim](docs/trim.md), [browser playability](docs/make-playable.md), [privacy strip](docs/strip.md), [repair](docs/repair.md), [reconstruction](docs/reconstruction.md), [packaging](docs/packaging.md), [subtitles](docs/subtitles.md), [captions](docs/captions.md), [platforms](docs/platforms.md).
- **What changed:** [CHANGELOG.md](CHANGELOG.md).
- **Building from source:** [docs/building.md](docs/building.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE), at your option. Copyright (c) Recursive AI, LLC. Test media provenance and third-party notices are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
