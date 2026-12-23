# Pushing segments: `SegmentParser`

`SegmentParser` reads a fragmented MP4 or a WebM/Matroska byte stream that arrives in pieces, in the segment formats of
Media Source Extensions (the W3C ISO BMFF and WebM byte stream formats). The demuxers pull from a source and need a
thread to wait in; the parser is pushed to, runs on the calling thread and never waits. It reads boxes, elements and
blocks with the same code as the demuxers, so packets carry the same times, flags and bytes.

```csharp
using SegmentParser parser = new(MediaFormatId.IsoBmff);   // or MediaFormatId.Matroska for WebM

void OnAppend(ReadOnlySpan<byte> data)
{
    parser.Append(data);
    SegmentEvent next;
    while ((next = parser.Read()) != SegmentEvent.NeedData)     // throws MediaFormatException on bad input
    {
        switch (next)
        {
            case SegmentEvent.InitializationSegment:
                Configure(parser.Tracks, parser.Duration);
                break;
            case SegmentEvent.Packet:
                PacketView packet = parser.Current;             // valid until the next call: copy to keep
                Queue(packet.Info, packet.Data);
                break;
            case SegmentEvent.MediaSegmentStart:
            case SegmentEvent.MediaSegmentEnd:
                break;
        }
    }
}

void Abort() => parser.Reset();   // drops partial input, keeps the initialization segment
```

`parser.LastBlockAdditional` is the BlockAdditional of the current packet in a WebM or Matroska stream, such as the alpha plane of a video frame; it is empty otherwise.

## Segments and events

| | ISO BMFF | WebM / Matroska |
|---|---|---|
| Initialization segment | `ftyp`, then `moov` | EBML header, Segment header, Info, then Tracks |
| `InitializationSegment` | the last byte of `moov` | the last byte of Tracks |
| Media segment | optional `styp`, `moof`, one or more `mdat` | one Cluster |
| `MediaSegmentStart` | the box header of `styp`, else of `moof` | the Cluster header |
| `Packet` | the last byte of the sample | the last byte of the SimpleBlock or BlockGroup |
| `MediaSegmentEnd` | the end of the `mdat` holding the last sample | known size: its last byte; unknown size: the ID of the next top-level element |

A later initialization segment may come between media segments and replaces the tracks, their configuration and their
defaults. The parser does not compare it with the earlier one; that rule belongs to the source buffer.

Boxes and elements that carry no frames are skipped: `styp`, `sidx`, `prft`, `emsg`, `free`, `mfra`, any other box
between segments; Cues, SeekHead, Chapters, Tags, Attachments and Void between Clusters.

## Times and durations

Decode times come from `tfdt` and the Cluster Timestamp alone, so a segment can be appended on its own after the
initialization segment. Edit lists and `CodecDelay` are applied as the demuxers apply them. As there, Matroska video has
no decode time (`Dts` is unknown).

Where a Matroska file states no duration for an Opus or Vorbis packet, the parser takes it from the packet (the Opus TOC
byte; the Vorbis block size), in the codec's sample rate, and places the later frames of a lace after the earlier ones.
The demuxer leaves these durations unknown. A short Vorbis block overlaps the block before it, so for the first one after
an initialization segment or a `Reset` the parser assumes that block was short too.

## What is rejected

`Read` throws `MediaFormatException`, and throws again until `Reset`. Both formats: a media segment before a complete
initialization segment, data that is not a box or element, and structures the demuxers would report as errors.

ISO BMFF: `moov` without `ftyp`, without `mvex`, or describing samples; external data references; a `moof` without
`traf`; a `traf` without `tfhd` or `tfdt`; addressing other than movie-fragment relative (a base data offset, a first
`trun` without a data offset, several `traf` without default-base-is-moof); samples outside the `mdat` boxes, or before
data already read; a new segment before the last one's samples arrived; a box of size 0.

WebM: Tracks before Info; a Segment size too small for them; a block before the Cluster's Timestamp or outside a Cluster;
a block that cannot be read; a top-level element inside a Cluster of known size; an element other than those listed above
between Clusters; in a `webm` file, blocks of one track out of time order within a Cluster.

`MediaLimitExceededException` reports input that asks for more than `MediaLimits` allows.

## What is not checked

- WebM asks that the blocks of all tracks together be in time order and that every Cluster hold a block of each audio and
  video track. Common muxers break both by a few milliseconds or in the last Cluster, so neither is enforced.
- Whether the `ftyp` brands are supported, whether a fragment conforms to them, and whether parameter sets are present in
  the samples or the sample entry.
- A track fragment or block for an undeclared track is skipped with a warning in `Defects`.

## Memory

The parser holds the structure or sample being assembled (`MaxAllocationBytes`, `MaxPacketBytes`) plus what has been
appended and not yet read, so drain it after each `Append`. Box and element contents that nobody needs are dropped without
being buffered. Once its buffers have reached their working size, appending and reading packets allocates nothing.
