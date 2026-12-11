# OneMedia

**Media files in .NET without ffmpeg: read, remux, trim, tag, repair and package MP4/MOV, Matroska/WebM, MPEG-TS, AVI, ASF, Ogg, FLAC, MP3, WAV and more in pure managed code.** Containers, metadata and subtitles; no decoding. Every edit copies the audio and video bytes unchanged, reads only the bytes it needs, and runs anywhere .NET 10 does, NativeAOT and browser WebAssembly included. Unaffiliated with other products or companies named OneMedia.

This readme is shared by three packages: `RecursiveAI.OneMedia` (the library), `RecursiveAI.OneMedia.Audio` (decodes audio tracks with [OneAudio](https://www.nuget.org/packages/RecursiveAI.OneAudio)) and `RecursiveAI.OneMedia.Tool` (the `onemedia` command-line tool).

```
dotnet add package RecursiveAI.OneMedia
```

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

- **Checked against the reference tools:** packets equal ffprobe's on 962 corpus files; tags and capture facts agree with ExifTool and MediaInfo, including on 193 real device recordings.
- **Cheap on large and remote files:** opening a 4.38 GB MP4 reads 166 KB, where ffprobe reads 1.7 MB and MediaInfo 23.6 MB.
- **Faster than the managed alternatives:** 0.39 times the time of the fastest of SharpMP4, TagLib#, ATL.NET, MetadataExtractor and NEbml on the geometric mean.
- **More than tags:** browser playability, repair of damaged and cut-off files, HLS and DASH packaging, a privacy strip, capture facts and telemetry, and subtitles and captions.

See the [README](https://github.com/recursive-ai-oss/onemedia-csharp#readme), the [support and evidence tables](https://github.com/recursive-ai-oss/onemedia-csharp/blob/main/docs/support.md) and the [changelog](https://github.com/recursive-ai-oss/onemedia-csharp/blob/main/CHANGELOG.md).

Licensed under MIT OR Apache-2.0. Copyright (c) Recursive AI, LLC.
