using System.Linq;
using RecursiveAI.OneMedia.Captions;
using RecursiveAI.OneMedia.Captions.Cea608;
using RecursiveAI.OneMedia.Captions.Teletext;
using RecursiveAI.OneMedia.Codecs.Captions;
using System.Buffers;
using RecursiveAI.OneMedia.Metadata;
using RecursiveAI.OneMedia.Metadata.Telemetry;
using RecursiveAI.OneMedia.Tags;
using RecursiveAI.OneMedia.Writing;

namespace RecursiveAI.OneMedia;

/// <summary>
/// An opened media file: what the container says about itself (format, tracks, duration, defects) and its packets. Created by
/// <see cref="Media.Open(string, CancellationToken)"/> and its overloads. The tracks are immutable neutral descriptions; the packets come from the
/// demuxer, which is reachable as <see cref="Demuxer"/> or <see cref="AsyncDemuxer"/> for everything the happy path does not offer.
/// Not thread-safe.
/// </summary>
public sealed class MediaFile : IDisposable, IAsyncDisposable
{
    private IDemuxer? _sync;
    private readonly IAsyncDemuxer? _async;

    private MediaFile(IDemuxer? sync, IAsyncDemuxer? async)
    {
        _sync = sync;
        _async = async;
    }

    /// <summary>Opens a seekable source with the registered formats. The file owns the source and disposes it, also when opening fails.</summary>
    /// <param name="source">The source, from offset 0.</param>
    /// <param name="registry">The formats to try; <see cref="MediaFormats.Default"/> when null.</param>
    /// <param name="options">Limits and defect log; <see cref="MediaOpenOptions.Default"/> when null. <see cref="MediaOpenOptions.LeaveOpen"/> is honoured.</param>
    /// <param name="cancellationToken">Observed while the headers are read.</param>
    /// <returns>The opened file; the caller disposes it.</returns>
    /// <exception cref="UnsupportedMediaException">No registered format recognises the data, or the format has no reader.</exception>
    /// <exception cref="MediaFormatException">The data is not valid for the format it was recognised as.</exception>
    /// <exception cref="MediaLimitExceededException">The data asks for more than the limits allow.</exception>
    public static MediaFile Open(IMediaSource source, MediaFormatRegistry? registry = null, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            return new MediaFile((registry ?? MediaFormats.Default).Open(source, options, cancellationToken), null) { SourcePath = (source as FileMediaSource)?.Path, _openRegistry = registry, _openOptions = options };
        }
        catch
        {
            if (options?.LeaveOpen != true)
            {
                source.Dispose();
            }

            throw;
        }
    }

    /// <summary>
    /// Opens a source that can only be read once, front to back (a pipe, a socket, a non-seekable stream), with the registered formats that
    /// can be read that way: Matroska/WebM, MP4 whose layout allows it (fragmented, or <c>moov</c> before <c>mdat</c>), ASF and the
    /// elementary-stream formats. The file owns the source and disposes it, also when opening fails.
    /// </summary>
    /// <remarks>
    /// Such a file can be read once. A second <see cref="Packets"/> pass, or reading another track after the first, raises
    /// <see cref="MediaReadStateException"/> with <see cref="MediaReadStateReason.CannotRewind"/>; open the data again to read it twice.
    /// </remarks>
    /// <param name="source">The source, from its first byte.</param>
    /// <param name="registry">The formats to try; <see cref="MediaFormats.Default"/> when null.</param>
    /// <param name="options">Limits and defect log; <see cref="MediaOpenOptions.LeaveOpen"/> is honoured.</param>
    /// <param name="cancellationToken">Observed while the headers are read.</param>
    /// <returns>The opened file; the caller disposes it.</returns>
    /// <exception cref="UnsupportedMediaException">The data is not recognised, or its format needs a seekable source.</exception>
    /// <exception cref="MediaFormatException">The data is not valid for its format.</exception>
    public static MediaFile Open(IForwardMediaSource source, MediaFormatRegistry? registry = null, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            return new MediaFile((registry ?? MediaFormats.Default).Open(source, options, cancellationToken), null);
        }
        catch
        {
            if (options?.LeaveOpen != true)
            {
                source.Dispose();
            }

            throw;
        }
    }

    /// <summary>Opens an asynchronous (ranged or remote) source with the registered formats.</summary>
    /// <param name="source">The source, from offset 0.</param>
    /// <param name="registry">The formats to try; <see cref="MediaFormats.Default"/> when null.</param>
    /// <param name="options">Limits and defect log.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The opened file; the caller disposes it. Packets are read with <see cref="PacketsAsync"/>.</returns>
    /// <exception cref="UnsupportedMediaException">No registered format recognises the data, or the format has no asynchronous reader.</exception>
    public static async ValueTask<MediaFile> OpenAsync(IAsyncMediaSource source, MediaFormatRegistry? registry = null, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        registry ??= MediaFormats.Default;
        try
        {
            FormatMatch? match = await registry.SniffAsync(source, cancellationToken).ConfigureAwait(false);
            if (match is null)
            {
                throw new UnsupportedMediaException("The data is not in any registered format.");
            }

            if (match.Value.Format is not IMediaFormat format)
            {
                throw new UnsupportedMediaException($"{match.Value.Format.DisplayName} is recognised but this program has no reader for it.");
            }

            return new MediaFile(null, await format.OpenAsync(source, options ?? MediaOpenOptions.Default, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            if (options?.LeaveOpen != true)
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Opens a file that another process is still appending to (a fragmented MP4, a live Matroska, a transport stream, an FLV) and reads it as it grows.
    /// Reading reaches the current end, waits for more under <paramref name="policy"/>, and ends when the policy gives up or says the writer is done.
    /// </summary>
    /// <remarks>
    /// The file is read once, front to back, like any source that cannot seek. A progressive MP4/MOV whose movie box comes after the media data
    /// cannot be read until it is finished and raises <see cref="MediaFormatException"/> with code <c>isobmff.moov-not-written</c> in its message's defect.
    /// </remarks>
    /// <param name="path">The file; if it does not exist yet, opening waits for it under the policy.</param>
    /// <param name="policy">When to wait and when to stop.</param>
    /// <param name="registry">The formats to try; <see cref="MediaFormats.Default"/> when null.</param>
    /// <param name="options">Limits and defect log.</param>
    /// <param name="cancellationToken">Cancels the waits while opening; reading is cancelled through the token given to the demuxer's own calls.</param>
    /// <returns>The opened file; the caller disposes it.</returns>
    /// <exception cref="FileNotFoundException">The file did not appear before the policy gave up.</exception>
    /// <exception cref="UnsupportedMediaException">The format cannot be read from a source that cannot seek.</exception>
    /// <exception cref="MediaFormatException">The data is not valid, or a progressive MP4 has no movie box yet.</exception>
    public static MediaFile OpenGrowing(string path, Streaming.Sources.GrowthPolicy policy, MediaFormatRegistry? registry = null, MediaOpenOptions? options = null, CancellationToken cancellationToken = default) =>
        Open(Streaming.Sources.GrowingFileSource.Open(path, policy, cancellationToken), registry, options, cancellationToken);

    /// <summary>
    /// Opens an HLS or DASH presentation whose playlist and segments are fetched through a resolver (HTTP range requests, blob storage), as one media file read
    /// with <see cref="PacketsAsync"/>.
    /// </summary>
    /// <param name="location">The absolute location of the playlist or manifest.</param>
    /// <param name="resolver">Maps a location to a ranged source.</param>
    /// <param name="options">Variant choice and live behaviour.</param>
    /// <param name="open">Limits and defect log.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The opened file; the caller disposes it.</returns>
    /// <exception cref="UnsupportedMediaException">The resource is neither playlist nor manifest, or a segment is in no registered format.</exception>
    /// <exception cref="MediaFormatException">The playlist or the first segment is malformed.</exception>
    public static async ValueTask<MediaFile> OpenPresentationAsync(Uri location, Streaming.Sources.IPresentationResolver resolver, Streaming.Sources.PresentationOptions? options = null, MediaOpenOptions? open = null, CancellationToken cancellationToken = default) =>
        new(null, await Streaming.Sources.PresentationSource.OpenAsync(location, resolver, options, open, cancellationToken).ConfigureAwait(false));

    private MediaMetadata? _metadata;

    // The path of the file this was opened from, when it was opened from one; tag writes need it.
    private string? SourcePath { get; init; }

    /// <summary>
    /// Writes the tags staged on <see cref="Tags"/> (title, artist, pictures…) by atomic replacement of the file: a temporary file next to it, then a rename. Only metadata
    /// ranges change; media payload bytes are copied. A file opened from a path closes its own handle around the replace (Windows cannot replace an open file) and
    /// opens the new file afterwards, so this object then reads the saved file: <see cref="Tags"/>, <see cref="Tracks"/> and the rest are those of the new file and
    /// staged edits are cleared. Do not use packets, readers or demuxer references taken before the save. If the save fails the original is reopened and the staged edits are kept.
    /// </summary>
    /// <param name="cancellationToken">Cancels before the rename.</param>
    /// <returns>What was written to which tag system, what could not be represented, and the byte-level report.</returns>
    /// <exception cref="InvalidOperationException">The file was not opened from a path.</exception>
    /// <exception cref="UnsupportedMediaException">The format cannot be written.</exception>
    /// <exception cref="FileInUseException">Another process holds the file open on Windows; the original is untouched.</exception>
    public TagWriteReport Save(CancellationToken cancellationToken = default)
    {
        string path = WritePath;
        TagEdits edits = Tags.Pending;
        return WithHandleReleased(() => TagWriter.Save(path, edits, null, cancellationToken));
    }

    /// <summary>Writes the staged tags to a new file and leaves this one untouched.</summary>
    /// <param name="destination">The new file.</param>
    /// <param name="overwrite">True to replace an existing destination.</param>
    /// <param name="cancellationToken">Cancels before the file is complete.</param>
    /// <returns>The report.</returns>
    /// <exception cref="InvalidOperationException">The file was not opened from a path.</exception>
    public TagWriteReport SaveAs(string destination, bool overwrite = false, CancellationToken cancellationToken = default) => TagWriter.SaveAs(WritePath, destination, Tags.Pending, null, overwrite, cancellationToken);

    /// <summary>Writes the staged tags into the file itself, only within the padding it already has (ID3, FLAC, <c>free</c>, <c>Void</c>, <c>JUNK</c>). Not atomic.</summary>
    /// <param name="cancellationToken">Cancels before the first byte is written.</param>
    /// <returns>The report.</returns>
    /// <exception cref="PaddingRequiredException">The edit does not fit; the file is untouched.</exception>
    /// <exception cref="InvalidOperationException">The file was not opened from a path.</exception>
    public TagWriteReport SaveInPlace(CancellationToken cancellationToken = default)
    {
        string path = WritePath;
        TagEdits edits = Tags.Pending;
        return WithHandleReleased(() => TagWriter.SaveInPlace(path, edits, null, cancellationToken));
    }

    private MediaFormatRegistry? _openRegistry;
    private MediaOpenOptions? _openOptions;

    // Closes this file's own handle, runs a write that replaces or edits the file, then opens the file again whether or not the write succeeded.
    // A source the caller supplied and asked to leave open is not ours to close, so that case writes with the handle held (as before).
    private T WithHandleReleased<T>(Func<T> write)
    {
        string path = WritePath;
        if (_sync is null || _openOptions?.LeaveOpen == true)
        {
            return write();
        }

        _sync.Dispose();
        _sync = null;
        bool wrote = false;
        try
        {
            T result = write();
            wrote = true;
            return result;
        }
        finally
        {
            _sync = (_openRegistry ?? MediaFormats.Default).Open(FileMediaSource.Open(path), _openOptions, default);
            _readStarted = false;
            _generation++;
            if (wrote)
            {
                // Everything cached came from the old file.
                _metadata = null;
                _subtitles = null;
                _containerSubtitles = null;
                _telemetry = null;
                _resolved = null;
            }
        }
    }

    private string WritePath => SourcePath ?? throw new InvalidOperationException("Tags can be saved only for a file opened from a path.");

    /// <summary>
    /// The file's metadata: native tags, the common view and the basic facts. Read on first use from the demuxer's structure (no media data
    /// is read) and kept. A file opened from an asynchronous source must call <see cref="ReadMetadataAsync"/> first.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file came from an asynchronous source and <see cref="ReadMetadataAsync"/> has not run, or its format has no metadata reader.</exception>
    public MediaMetadata Metadata => _metadata ??= (_sync as IMetadataProvider ?? throw NotYetRead()).ReadMetadata();

    /// <summary>Reads the metadata from either kind of source and keeps it for <see cref="Metadata"/> and the properties built on it.</summary>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <returns>The metadata.</returns>
    /// <exception cref="InvalidOperationException">The format has no metadata reader.</exception>
    public async ValueTask<MediaMetadata> ReadMetadataAsync(CancellationToken cancellationToken = default) =>
        _metadata ??= _async is IAsyncMetadataProvider a ? await a.ReadMetadataAsync(cancellationToken).ConfigureAwait(false)
            : _sync is IMetadataProvider p ? p.ReadMetadata(cancellationToken) : throw NotYetRead();

    /// <summary>The common tag view over the movie-level tags: title, artist, comment, pictures and the rest. Read-only.</summary>
    public CommonTags Tags => Metadata.Tags;

    private readonly List<EvidenceSet> _extraEvidence = [];
    private readonly List<TelemetryChannel> _attachedTelemetry = [];
    private IFactResolver _resolver = DefaultFactResolver.Instance;
    private MediaFacts? _resolved;
    private bool _useFileEvidence;
    private bool _useFileSystemTime = true;

    /// <summary>
    /// The facts resolver. Defaults to <see cref="DefaultFactResolver.Instance"/> (docs/facts.md); assign another <see cref="IFactResolver"/> to change how
    /// <see cref="CaptureTime"/>, <see cref="Location"/>, <see cref="Device"/> and the other facts are decided. Assigning discards the resolved facts so the next read uses the new resolver.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public IFactResolver Resolver
    {
        get => _resolver;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _resolver = value;
            _resolved = null;
        }
    }

    /// <summary>
    /// Adds a sidecar as evidence (XMP, Sony XML or DJI SRT; detected from its content). Its readings join the candidate lists of <see cref="CaptureTime"/> and the other
    /// facts; where they rank is the resolver's decision.
    /// </summary>
    /// <param name="path">The sidecar file; at most <see cref="MediaLimits.MaxTagBytes"/> bytes are read.</param>
    /// <returns>The evidence that was read, with its defects, or <c>null</c> when the file is not a recognised sidecar (nothing is added).</returns>
    public EvidenceSet? AddSidecar(string path)
    {
        using FileStream fs = File.OpenRead(path);
        EvidenceSet? set = Sidecars.Read(fs);
        if (set is not null)
        {
            AddEvidence(set);
        }

        return set;
    }

    /// <summary>Adds already-read evidence (a sidecar parsed elsewhere, an <see cref="Exif.ExifBlock"/>'s <c>ToEvidence()</c>).</summary>
    /// <param name="evidence">The evidence.</param>
    public void AddEvidence(EvidenceSet evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        _extraEvidence.Add(evidence);
        _resolved = null;
    }

    /// <summary>
    /// Whether <see cref="AddSidecarsBesideFile"/> also offers the file's last-write time as the last-resort capture-time candidate. Default true. The time
    /// changes whenever the file is copied or saved, so a caller that wants repeatable output turns it off; the file-name candidate is not affected.
    /// </summary>
    public bool UseFileSystemTime
    {
        get => _useFileSystemTime;
        set
        {
            _useFileSystemTime = value;
            _resolved = null;
        }
    }

    /// <summary>
    /// Adds the sidecars found beside the file by the documented lookup rule (<see cref="SidecarLookup"/>): <c>name.xmp</c>, Sony <c>nameM01.XML</c> and DJI <c>name.SRT</c>
    /// in the file's own directory. Also turns on the file-name and file-system times as last-resort capture-time candidates. Only this call looks beside the file.
    /// </summary>
    /// <returns>The paths added; empty when nothing was found or the file was not opened from a path.</returns>
    public IReadOnlyList<string> AddSidecarsBesideFile()
    {
        _useFileEvidence = true;
        _resolved = null;
        List<string> added = [];
        if (SourcePath is { } path)
        {
            foreach (string sidecar in SidecarLookup.Find(path))
            {
                if (AddSidecar(sidecar) is not null)
                {
                    added.Add(sidecar);
                }
            }
        }

        return added;
    }

    /// <summary>
    /// Attaches telemetry channels decoded elsewhere (or filtered) as evidence: the first valid GPS fix and its UTC time become candidates. Telemetry read through
    /// <see cref="Telemetry"/> is evidence too, once it has been read; the facts never trigger that read themselves, so a facts-only open stays structural.
    /// </summary>
    /// <param name="streams">The channels.</param>
    public void AttachTelemetry(IEnumerable<TelemetryChannel> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        _attachedTelemetry.AddRange(streams);
        _resolved = null;
    }

    /// <summary>
    /// Every fact resolved by <see cref="Resolver"/> from the container, the added sidecars and the attached telemetry. Each fact lists all its candidates,
    /// best first, and says which won and why (<see cref="Fact{T}.Resolution"/>). Computed on first use and after evidence or the resolver changes.
    /// </summary>
    public MediaFacts Facts => _resolved ??= _resolver.Resolve(BuildEvidence());

    private FactEvidence BuildEvidence()
    {
        FactEvidence e = FactEvidence.FromContainer(Metadata.Facts) with { Telemetry = [.. _attachedTelemetry, .. _telemetry ?? []] };
        foreach (EvidenceSet set in _extraEvidence)
        {
            e = e.With(set);
        }

        if (_useFileEvidence && SourcePath is { } path)
        {
            e = e with { FileName = Path.GetFileName(path) };
            if (_useFileSystemTime)
            {
                e = e with { FileSystemTimeUtc = File.GetLastWriteTimeUtc(path) };
            }
        }

        return e;
    }

    /// <summary>When the recording was made, with every candidate (<see cref="Fact{T}.Candidates"/>), best first, and the winner's reason (<see cref="Fact{T}.Resolution"/>).</summary>
    public Fact<MediaDateTime> CaptureTime => Facts.CaptureTime;

    /// <summary>Where the recording was made, with its candidates.</summary>
    public Fact<GeoLocation> Location => Facts.Location;

    /// <summary>The recording device: make, model, software and serial number, each with its candidates.</summary>
    public DeviceFacts Device => Facts.Device;

    /// <summary>The display rotation of the first video track, with its candidates.</summary>
    public Fact<VideoOrientation> Rotation => Facts.Orientation;

    /// <summary>Raw access to the native tags: <c>media.Native["udta", "©day"]</c>, and <see cref="MediaNative.Reader"/> for the demuxer itself.</summary>
    public MediaNative Native => new(this);

    private InvalidOperationException NotYetRead() => new(_sync is null ? "Call ReadMetadataAsync first for a file opened from an asynchronous source." : "This format has no metadata reader.");

    // Remembers which file a track was handed out by, so extensions on a track (such as Decode in the audio package) can find it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MediaTrack, MediaFile> s_owners = new();

    private IReadOnlyList<MediaTrack> Owned(IReadOnlyList<MediaTrack> tracks)
    {
        foreach (MediaTrack t in tracks)
        {
            s_owners.AddOrUpdate(t, this);
        }

        return tracks;
    }

    /// <summary>The file that handed out <paramref name="track"/> through <see cref="Tracks"/>, <see cref="Video"/> or <see cref="Audio"/>; null for a track from anywhere else.</summary>
    internal static MediaFile? OwnerOf(MediaTrack track) => s_owners.TryGetValue(track, out MediaFile? f) ? f : null;

    private IMediaContainer Container => (IMediaContainer?)_sync ?? _async!;

    /// <summary>The container format the data was read as.</summary>
    public MediaFormatId Format => Container.Format;

    /// <summary>The tracks in container order.</summary>
    public IReadOnlyList<MediaTrack> Tracks => Owned(Container.Tracks);

    /// <summary>The duration the container states about itself (movie header, fragment header or Segment information), or <see cref="MediaTime.Unknown"/>. It can disagree with the tracks.</summary>
    public MediaTime ContainerDuration => Container.Duration;

    /// <summary>
    /// The longest audio, video or subtitle track duration as presented (data tracks count only when no other track states one): the sum of the edit list's segments (ISO/IEC 14496-12 §8.6.6) when the track has one, else the media
    /// header's duration; <see cref="MediaTime.Unknown"/> when no track states one (Matroska, fragmented files).
    /// </summary>
    public MediaTime TracksDuration
    {
        get
        {
            // Data tracks (telemetry, timecode, camera-private data) do not set the length of the recording: a drone's telemetry track can be
            // longer than its picture. They count only when nothing else states a duration (a file of telemetry alone).
            MediaTime longest = Longest(includeData: false);
            return longest.IsKnown ? longest : Longest(includeData: true);
        }
    }

    private MediaTime Longest(bool includeData)
    {
        MediaTime longest = MediaTime.Unknown;
        foreach (MediaTrack t in Container.Tracks)
        {
            if (!includeData && t.Kind == TrackKind.Data)
            {
                continue;
            }

            MediaTime d = PresentedDuration(t);
            if (d.IsKnown && (!longest.IsKnown || d > longest))
            {
                longest = d;
            }
        }

        return longest;
    }

    private static MediaTime PresentedDuration(MediaTrack t)
    {
        // A reader that has applied the edits or the gapless trim to the track's duration states it there.
        if (t.MediaDuration != t.Duration)
        {
            return t.Duration;
        }

        if (t.Edit.Edits is { Count: > 0 } edits)
        {
            MediaTime total = default;
            foreach (EditSegment e in edits)
            {
                if (!e.Duration.IsKnown)
                {
                    return t.Duration;
                }

                total = total.Add(e.Duration, MediaRounding.NearestAwayFromZero);
                if (!TimeBounds.Allows(total.Ticks, total.Timescale))
                {
                    // Edits that add up to more than any recording: the list says nothing useful about the length.
                    return t.Duration;
                }
            }

            if (total.Ticks > 0)
            {
                return total;
            }
        }

        return t.Duration;
    }

    /// <summary>
    /// The duration to present: the container's own figure, unless a track without an edit list is longer than it (a movie header shorter than its
    /// tracks), in which case that track wins, as in other tools (data tracks such as telemetry never win); with no container figure, <see cref="TracksDuration"/>. A track with an edit list never
    /// overrides the container: its list may repeat or trim media, and the movie header already accounts for it. The exception is a gapless tag
    /// (<c>iTunSMPB</c>), which the movie header does not know of: when the header is no longer than the samples of the track the tag trims,
    /// <see cref="TracksDuration"/> wins. Both figures stay available as
    /// <see cref="ContainerDuration"/> and <see cref="TracksDuration"/>.
    /// </summary>
    public MediaTime ExactDuration
    {
        get
        {
            if (!ContainerDuration.IsKnown)
            {
                return TracksDuration;
            }

            if (ContainerCountsTrimmedSamples())
            {
                return TracksDuration;
            }

            MediaTime best = ContainerDuration;
            foreach (MediaTrack t in Container.Tracks)
            {
                if (t.Kind != TrackKind.Data && t.Edit.Edits is not { Count: > 0 } && t.Duration.IsKnown && t.Duration > best)
                {
                    best = t.Duration;
                }
            }

            return best;
        }
    }

    // Whether the container's figure is that of a gapless-trimmed track before the trim: no longer than its samples or its edits, to one tick
    // of the container's clock. A figure beyond that comes from something else, which keeps it.
    private bool ContainerCountsTrimmedSamples()
    {
        foreach (MediaTrack t in Container.Tracks)
        {
            if (!t.IsGaplessTrimmed || !t.Duration.IsKnown || !t.MediaDuration.IsKnown)
            {
                continue;
            }

            MediaTime untrimmed = t.MediaDuration;
            if (t.Edit.StartTime.IsKnown)
            {
                untrimmed = untrimmed.Add(t.Edit.StartTime, MediaRounding.Ceiling);
            }

            MediaTime edited = default;
            foreach (EditSegment e in t.Edit.Edits ?? [])
            {
                if (e.Duration.IsKnown && TimeBounds.Allows(edited.Ticks, edited.Timescale))
                {
                    edited = edited.Add(e.Duration, MediaRounding.Ceiling);
                }
            }

            if (edited > untrimmed)
            {
                untrimmed = edited;
            }

            MediaTime tick = new(1, ContainerDuration.Timescale);
            if (t.Duration < untrimmed && ContainerDuration <= untrimmed.Add(tick, MediaRounding.Ceiling))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The <see cref="ExactDuration"/> as a <see cref="TimeSpan"/> (rounded to the nearest tick), or null when nothing states one.</summary>
    public TimeSpan? Duration => ExactDuration.IsKnown ? ExactDuration.ToTimeSpan() : null;

    /// <summary>Deviations found so far; grows as packets are read.</summary>
    public DefectLog Defects => Container.Defects;

    /// <summary>True when the file's content is protected (encrypted or under digital rights management). Its tracks and metadata are readable; no payloads are delivered.</summary>
    public bool IsProtected => Container.IsProtected;

    /// <summary>The first video track marked default, else the first video track; null when there is none.</summary>
    public MediaTrack? Video => FirstOf(TrackKind.Video);

    /// <summary>The first audio track marked default, else the first audio track; null when there is none.</summary>
    public MediaTrack? Audio => FirstOf(TrackKind.Audio);

    /// <summary>The synchronous demuxer, or null when the file was opened from an asynchronous source.</summary>
    public IDemuxer? Demuxer => _sync;

    /// <summary>The asynchronous demuxer, or null when the file was opened from a seekable source.</summary>
    public IAsyncDemuxer? AsyncDemuxer => _async;

    /// <summary>The facts that decide browser playability: container key, content type, <c>codecs</c> string, segmentation and per-track profile data.</summary>
    /// <returns>The description. Reads nothing beyond what opening the file read.</returns>
    public Playback.PlaybackDescription DescribePlayback() => Playback.PlaybackDescription.Of(this);

    /// <summary>Whether the file plays in a browser profile, and if not, why not, per mode and per track.</summary>
    /// <param name="profile">One of <see cref="Playback.BrowserProfiles"/> or a profile built by the caller.</param>
    /// <returns>The verdict; its blockers say whether a remux or an audio transcode would fix each reason.</returns>
    public Playback.PlaybackVerdict CanPlay(Playback.BrowserProfile profile) => Playback.Playability.Check(DescribePlayback(), profile);

    private MediaTrack? FirstOf(TrackKind kind)
    {
        MediaTrack? first = null;
        foreach (MediaTrack t in Owned(Container.Tracks))
        {
            if (t.Kind != kind)
            {
                continue;
            }

            if ((t.Disposition & TrackDisposition.Default) != 0)
            {
                return t;
            }

            first ??= t;
        }

        return first;
    }

    // A file has one read position. The first read starts from where Open left it; every later read first returns to the start, when the
    // source can seek, and otherwise fails. Each read takes a new generation number, and an older reader that is still alive fails on its next
    // call instead of returning packets from a position someone else moved. Silent empty output is never the result.
    private bool _readStarted;
    private int _generation;
    private List<SubtitleTrack>? _subtitles;

    private IReadOnlyList<TelemetryChannel>? _telemetry;

    private List<SubtitleTrack>? _containerSubtitles;

    /// <summary>
    /// The subtitle tracks the container itself lists, without reading any media data: text tracks (MP4, MOV and 3GP timed text, WebVTT and TTML in ISO;
    /// Matroska SubRip, ASS and WebVTT; WebM WebVTT) and bitmap tracks (PGS, VobSub, DVB subtitles), in container order. Cheap: nothing beyond what opening read.
    /// Captions inside video and teletext pages are not here; see <see cref="Subtitles"/>.
    /// </summary>
    public IReadOnlyList<SubtitleTrack> ContainerSubtitles => _containerSubtitles ??= ListContainerSubtitles();

    private List<SubtitleTrack> ListContainerSubtitles()
    {
        List<SubtitleTrack> list = [];
        foreach (MediaTrack t in Tracks)
        {
            TextTrackFormat f = TextTracks.FormatOf(t);
            if (f != TextTrackFormat.Unknown)
            {
                list.Add(new SubtitleTrack(this, t, f));
            }
            else if (BitmapSubtitles.CanDecode(t))
            {
                MediaTrack track = t;
                list.Add(new SubtitleTrack(this, t, SubtitleKind.Bitmap, t.CodecTag ?? t.Codec.Name, null, null, () => BitmapSubtitles.ReadTrack(this, track)));
            }
        }

        return list;
    }

    /// <summary>
    /// Every subtitle source the file carries, in one list with one cue model: the <see cref="ContainerSubtitles"/> (text and bitmap tracks), then the
    /// teletext subtitle pages (one entry per page found, per teletext stream), then the CEA-608 channels and CEA-708 services that carry captions, in
    /// track order. Each entry has its <see cref="SubtitleTrack.Kind"/>, language, codec and cues.
    /// </summary>
    /// <remarks>
    /// <b>Cost.</b> Listing teletext pages and embedded captions has to look at the media data: the first access reads every teletext packet and every
    /// H.264, HEVC or MPEG-2 video sample (and each <c>c608</c> track) of the file once, front to back, and keeps the decoded caption screens in memory;
    /// other tracks' payloads are skipped where the container allows. That is a full read of the video for a file with caption-capable video, so use
    /// <see cref="ContainerSubtitles"/> when only the tracks matter. The scan runs on the first access and the result is kept; opening the file and
    /// reading its metadata never scan. A file opened from an asynchronous source, or whose source cannot rewind after an earlier read, lists the
    /// container tracks only.
    /// </remarks>
    /// <exception cref="MediaLimitExceededException">The data asks for more than the limits allow.</exception>
    public IReadOnlyList<SubtitleTrack> Subtitles => _subtitles ??= ListAllSubtitles();

    private List<SubtitleTrack> ListAllSubtitles()
    {
        List<SubtitleTrack> list = [.. ContainerSubtitles];
        if (_sync is null)
        {
            return list;
        }

        try
        {
            AddTeletext(list);
            AddEmbeddedCaptions(list);
        }
        catch (MediaReadStateException e) when (e.Reason == MediaReadStateReason.CannotRewind)
        {
            // A source that cannot rewind lists what it can.
        }

        return list;
    }

    private void AddTeletext(List<SubtitleTrack> list)
    {
        IDemuxer demuxer = _sync!;
        bool any = false;
        foreach (MediaTrack t in Tracks)
        {
            any |= TeletextExtractor.IsTeletext(t);
        }

        if (!any)
        {
            return;
        }

        BeginRead();
        IReadOnlyList<TeletextTrackSubtitles> found;
        try
        {
            found = TeletextExtractor.ReadAll(demuxer);
        }
        finally
        {
            foreach (MediaTrack t in demuxer.Tracks)
            {
                demuxer.SetTrackEnabled(t.Index, true);
            }
        }

        foreach (TeletextTrackSubtitles ts in found)
        {
            MediaTrack carrier = Tracks[ts.TrackIndex];
            foreach (TeletextSubtitleTrack page in ts.Subtitles)
            {
                TeletextSubtitleTrack p = page;
                string label = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{p.Page.Magazine}{p.Page.Number:X2}");
                list.Add(new SubtitleTrack(this, carrier, SubtitleKind.Teletext, TeletextExtractor.CodecName, label, p.Language, () => p.Document));
            }
        }
    }

    private void AddEmbeddedCaptions(List<SubtitleTrack> list)
    {
        foreach (MediaTrack t in Tracks)
        {
            bool c608 = CaptionExtractor.IsClosedCaptionTrack(t);
            if (!c608 && !(t.Kind == TrackKind.Video && CaptionExtractor.ForTrack(t) is not null))
            {
                continue;
            }

            EmbeddedCaptions captions = EmbeddedCaptions.Read(this, t);
            string? language = t.Language;
            foreach (Cea608Channel channel in captions.Cea608.Select(c => c.Channel).Distinct().Order())
            {
                Cea608Channel ch = channel;
                list.Add(new SubtitleTrack(this, t, SubtitleKind.Cea608, "cea608", ch.ToString(), language, () => CaptionCues.FromCea608(captions.Cea608, ch, language).Document));
            }

            foreach (int service in captions.Cea708.Select(c => c.Service).Distinct().Order())
            {
                int sv = service;
                list.Add(new SubtitleTrack(this, t, SubtitleKind.Cea708, "cea708", "service " + sv.ToString(System.Globalization.CultureInfo.InvariantCulture), language, () => CaptionCues.FromCea708(captions.Cea708, sv, language).Document));
            }
        }
    }

    /// <summary>
    /// The decoded telemetry of the file (GoPro GPMF, Google CAMM, Apple <c>mebx</c> tracks), one channel per sensor or key, read on first use and kept.
    /// Reads every telemetry sample into memory; stream a long recording with <see cref="TelemetryTrackReader"/> instead.
    /// Empty when the file has no telemetry track.
    /// </summary>
    /// <exception cref="MediaReadStateException">The file was opened from an asynchronous source, or its source cannot seek after an earlier read.</exception>
    public IReadOnlyList<TelemetryChannel> Telemetry
    {
        get
        {
            if (_telemetry is null)
            {
                _telemetry = TelemetryChannels.Read(this);
                _resolved = null; // the GPS time and first fix in the channels are evidence for the facts
            }

            return _telemetry;
        }
    }

    private IReadOnlyList<TimedEvents.EventChannel>? _events;

    /// <summary>
    /// The timed event streams of the file: QuickTime timecode tracks, SCTE 35 splice information and ID3 timed metadata in transport streams,
    /// and <c>emsg</c> events in fragmented MP4, each with its events typed and timed on the packet clock. Listing is cheap; a stream's
    /// <see cref="TimedEvents.EventChannel.Events"/> read its packets on first use. Empty when the file has none.
    /// </summary>
    public IReadOnlyList<TimedEvents.EventChannel> Events => _events ??= TimedEvents.MediaEvents.List(this);

    /// <summary>Opens a track's telemetry for one-at-a-time reading in constant memory (see <see cref="TelemetryTrackReader"/>).</summary>
    /// <param name="track">A telemetry track: <see cref="TelemetryTrackReader.FormatOf(MediaFile, MediaTrack)"/> is not <c>None</c>.</param>
    /// <returns>The reader; dispose it before reading the file another way.</returns>
    /// <exception cref="ArgumentException">The track is not a telemetry track.</exception>
    public TelemetryTrackReader OpenTelemetry(MediaTrack track) => TelemetryTrackReader.Open(this, track);

    /// <summary>The generation of the read in progress, for readers that must notice another read taking over.</summary>
    internal int CurrentReadGeneration => _generation;

    /// <summary>Starts a read: returns the file to its beginning if it was read before, and returns the read's generation. Other tracks must already be switched off.</summary>
    internal int BeginRead()
    {
        if (_readStarted)
        {
            if (_sync is null || !_sync.CanSeek)
            {
                throw new MediaReadStateException(MediaReadStateReason.CannotRewind, "The file was already read and its source cannot seek, so it cannot be read again. Open it again to read it twice.");
            }

            _sync.Seek(StartOfFile, SeekMode.PreviousKeyframe);
        }

        _readStarted = true;
        return ++_generation;
    }

    internal async ValueTask<int> BeginReadAsync(CancellationToken cancellationToken)
    {
        if (_readStarted)
        {
            if (!Container.CanSeek)
            {
                throw new MediaReadStateException(MediaReadStateReason.CannotRewind, "The file was already read and its source cannot seek, so it cannot be read again. Open it again to read it twice.");
            }

            if (_async is { } a)
            {
                await a.SeekAsync(StartOfFile, SeekMode.PreviousKeyframe, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _sync!.Seek(StartOfFile, SeekMode.PreviousKeyframe);
            }
        }

        _readStarted = true;
        return ++_generation;
    }

    // Earlier than any packet can be: about 34 years before zero, small enough that every container timescale rescales it without overflow.
    private static MediaTime StartOfFile => new(-(1L << 30), 1);

    /// <summary>Throws when a newer read has taken over the file since the read with this generation began.</summary>
    internal void EnsureCurrentRead(int generation)
    {
        if (generation != _generation)
        {
            throw new MediaReadStateException(MediaReadStateReason.Superseded, "This reader was superseded: the file was read again (another track, another decoder) after it began. Read one track at a time, and finish or dispose a reader before starting the next.");
        }
    }

    /// <summary>
    /// Reads the packets of one track as owned packets. Other tracks are switched off while the enumeration runs, so their payloads are not
    /// read, and switched on again when it ends. The consumer disposes each packet.
    /// </summary>
    /// <remarks>
    /// The first read of a file starts at its beginning. Every later read of the same file (another <c>Packets</c> pass, another track, or
    /// <c>Decode</c>) starts again from the beginning, which needs a source that can seek. Nothing is checked until the enumeration starts.
    /// </remarks>
    /// <param name="track">The track.</param>
    /// <returns>The packets in storage order.</returns>
    /// <exception cref="MediaReadStateException">When enumeration starts: the file was opened from an asynchronous source, so use <see cref="PacketsAsync"/> (<see cref="MediaReadStateReason.AsynchronousSource"/>); the file was read before and its source cannot seek (<see cref="MediaReadStateReason.CannotRewind"/>); or while enumerating: another read of the file began (<see cref="MediaReadStateReason.Superseded"/>).</exception>
    public IEnumerable<OwnedPacket> Packets(MediaTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        IDemuxer demuxer = _sync ?? throw new MediaReadStateException(MediaReadStateReason.AsynchronousSource, "This file was opened from an asynchronous source; use PacketsAsync.");
        foreach (MediaTrack t in demuxer.Tracks)
        {
            demuxer.SetTrackEnabled(t.Index, t.Index == track.Index);
        }

        int generation = BeginRead();
        try
        {
            while (true)
            {
                EnsureCurrentRead(generation);
                if (!demuxer.TryReadPacket(out PacketView view))
                {
                    break;
                }

                IMemoryOwner<byte> owner = MemoryPool<byte>.Shared.Rent(Math.Max(view.Data.Length, 1));
                view.Data.CopyTo(owner.Memory.Span);
                yield return new OwnedPacket(view.Info, owner);
            }
        }
        finally
        {
            if (generation == _generation)
            {
                foreach (MediaTrack t in demuxer.Tracks)
                {
                    demuxer.SetTrackEnabled(t.Index, true);
                }
            }
        }
    }

    /// <summary>Reads the packets of one track as owned packets, from either kind of source. Later reads start again from the beginning, as for <see cref="Packets"/>.</summary>
    /// <param name="track">The track.</param>
    /// <param name="cancellationToken">Checked before each packet.</param>
    /// <returns>The packets in storage order. The consumer disposes each one.</returns>
    /// <exception cref="MediaReadStateException">As for <see cref="Packets"/>.</exception>
    public async IAsyncEnumerable<OwnedPacket> PacketsAsync(MediaTrack track, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        IMediaContainer container = Container;
        foreach (MediaTrack t in container.Tracks)
        {
            container.SetTrackEnabled(t.Index, t.Index == track.Index);
        }

        int generation = await BeginReadAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_async is { } asyncDemuxer)
            {
                await foreach (OwnedPacket p in asyncDemuxer.ReadPacketsAsync(null, cancellationToken).ConfigureAwait(false))
                {
                    EnsureCurrentRead(generation);
                    yield return p;
                }
            }
            else
            {
                await foreach (OwnedPacket p in _sync!.ReadPacketsAsync(null, cancellationToken).ConfigureAwait(false))
                {
                    EnsureCurrentRead(generation);
                    yield return p;
                }
            }
        }
        finally
        {
            if (generation == _generation)
            {
                foreach (MediaTrack t in container.Tracks)
                {
                    container.SetTrackEnabled(t.Index, true);
                }
            }
        }
    }

    /// <summary>Closes the demuxer and, unless it was opened to leave it open, the source.</summary>
    public void Dispose()
    {
        _sync?.Dispose();
        if (_async is not null)
        {
            _async.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>Closes the demuxer and, unless it was opened to leave it open, the source.</summary>
    /// <returns>A task that completes when the source is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        _sync?.Dispose();
        if (_async is not null)
        {
            await _async.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Raw lookups over a file's native tags and the format reader behind it; see <see cref="MediaFile.Native"/>.</summary>
public readonly struct MediaNative
{
    private readonly MediaFile _file;

    internal MediaNative(MediaFile file) => _file = file;

    /// <summary>The first movie-level native tag with the system and key, or null.</summary>
    /// <param name="system">One of <see cref="TagSystems"/>.</param>
    /// <param name="key">The key as the system spells it.</param>
    public NativeTag? this[string system, string key] => _file.Metadata[system, key];

    /// <summary>Every native tag, movie or track level, with the system and key.</summary>
    /// <param name="system">One of <see cref="TagSystems"/>.</param>
    /// <param name="key">The key.</param>
    public IEnumerable<NativeTag> Find(string system, string key) => _file.Metadata.Find(system, key);

    /// <summary>
    /// The format reader itself (<c>IsoBmffDemuxer</c> or <c>MatroskaDemuxer</c> and their asynchronous twins), which exposes the
    /// format's own model: the movie box tree for ISO, track entries and info for Matroska.
    /// </summary>
    public object Reader => (object?)_file.Demuxer ?? _file.AsyncDemuxer!;
}
