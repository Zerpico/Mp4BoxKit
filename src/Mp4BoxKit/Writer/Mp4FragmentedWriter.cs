using System.Buffers;
using Mp4BoxKit.Boxes;
using Mp4BoxKit.Boxes.Fragmented;
using Mp4BoxKit.Writer.Fragments;
using Mp4BoxKit.Writer.Initialization;
using Mp4BoxKit.Writer;

namespace Mp4BoxKit;

/// <summary>Writes initialization and media segments for fragmented MP4.</summary>
public sealed class Mp4FragmentedWriter : Mp4Writer
{
    private bool _headerWritten;
    private IMemoryOwner<byte>? _initializationSegmentOwner;
    private int _initializationSegmentLength;
    private readonly FragmentSampleBuffer _pending = new();
    private FragmentBoundaryPolicy _boundaryPolicy = null!;
    private uint _sequence = 1;
    private readonly Action<Fmp4Segment>? _segmentReady;
    private readonly IFmp4SegmentSink? _sink;
    private readonly RandomAccessIndexWriter _randomAccess = new();
    private readonly Mp4FragmentedWriterOptions _options;
    private readonly MemoryPool<byte> _bufferPool;
    private readonly Fmp4SegmentOwnership _segmentOwnership;
    private long _bytesWritten;

    private Mp4FragmentedWriterOptions Options => _options;

    public Mp4FragmentedWriter(IMp4Output output, Mp4FragmentedWriterOptions? options = null)
        : this(output, options, null, null)
    {
    }

    public Mp4FragmentedWriter(IMp4Output output, Action<Fmp4Segment> segmentReady,
        Mp4FragmentedWriterOptions? options = null)
        : this(output, options,
            segmentReady ?? throw new ArgumentNullException(nameof(segmentReady)), null)
    {
    }

    public Mp4FragmentedWriter(IMp4Output output, IFmp4SegmentSink sink,
        Mp4FragmentedWriterOptions? options = null)
        : this(output, options, null,
            sink ?? throw new ArgumentNullException(nameof(sink)))
    {
    }

    public Mp4FragmentedWriter(Action<Fmp4Segment> segmentReady,
        Mp4FragmentedWriterOptions? options = null)
        : this(new DiscardingMp4Output(), segmentReady, options)
    {
    }

    public Mp4FragmentedWriter(IFmp4SegmentSink sink,
        Mp4FragmentedWriterOptions? options = null)
        : this(new DiscardingMp4Output(), sink, options)
    {
    }

    private Mp4FragmentedWriter(IMp4Output output, Mp4FragmentedWriterOptions? options,
        Action<Fmp4Segment>? segmentReady, IFmp4SegmentSink? sink) : base(output)
    {
        _options = options ?? new();
        if (Options.SegmentOwnership is not (Fmp4SegmentOwnership.Writer or Fmp4SegmentOwnership.Consumer))
            throw new ArgumentOutOfRangeException(nameof(Options.SegmentOwnership),
                "SegmentOwnership must be Writer or Consumer.");
        _bufferPool = Options.SegmentBufferPool ?? MemoryPool<byte>.Shared;
        _segmentOwnership = Options.SegmentOwnership;
        _segmentReady = segmentReady;
        _sink = sink;
        Initialize();
    }

    private void Initialize()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Options.MaxFragmentBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Options.MaxFragmentSamples);
        if (Options.TargetFragmentDuration is { } target && target <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Options.TargetFragmentDuration),
                "TargetFragmentDuration must be positive.");
        if (Options.FragmentBoundary is Fmp4FragmentBoundary.KeyFrameAfterTargetDuration
                or Fmp4FragmentBoundary.TargetDuration &&
            Options.TargetFragmentDuration is null)
            throw new ArgumentException(
                $"{Options.FragmentBoundary} requires TargetFragmentDuration.", nameof(Options));

        _boundaryPolicy = new FragmentBoundaryPolicy(Options);
        try
        {
            _bytesWritten = Output.Position;
        }
        catch (NotSupportedException)
        {
            _bytesWritten = 0;
        }
    }

    /// <summary>
    /// Returns the initialization segment generated once for this writer.
    /// The returned memory is owned by the writer and is valid until the writer is disposed.
    /// </summary>
    public ReadOnlyMemory<byte> InitializationSegment
    {
        get
        {
            ThrowIfDisposed();
            EnsureHeader();
            var owner = _initializationSegmentOwner
                ?? throw new InvalidOperationException("Initialization segment is not available.");
            return owner.Memory.Slice(0, _initializationSegmentLength);
        }
    }

    private IMemoryOwner<byte> RentInitializationBuffer(int length)
    {
        var owner = _bufferPool.Rent(length)
            ?? throw new InvalidOperationException("Segment buffer pool returned null.");
        if (owner.Memory.Length < length)
        {
            owner.Dispose();
            throw new InvalidOperationException(
                "Segment buffer pool returned a buffer smaller than requested.");
        }
        return owner;
    }

    private Fmp4Segment CreateInitializationSegmentCopy(long offset)
    {
        var source = _initializationSegmentOwner
            ?? throw new InvalidOperationException("Initialization segment is not available.");
        var segment = Fmp4Segment.Rent(
            _bufferPool, _initializationSegmentLength, Fmp4SegmentKind.Initialization, 0, offset);
        try
        {
            source.Memory.Span.Slice(0, _initializationSegmentLength).CopyTo(segment.WritableSpan);
            return segment;
        }
        catch
        {
            segment.Dispose();
            throw;
        }
    }

    private void EnsureHeader()
    {
        if (_headerWritten)
            return;
        EnsureWritable();
        LockTracks();
        var bytes = InitializationSegmentWriter.Serialize(TrackList);
        var owner = RentInitializationBuffer(bytes.Length);
        bytes.CopyTo(owner.Memory.Span);
        _initializationSegmentOwner = owner;
        _initializationSegmentLength = bytes.Length;
        var memory = owner.Memory.Slice(0, bytes.Length);
        var offset = _bytesWritten;
        try
        {
            Output.Write(memory.Span);
            _bytesWritten = checked(_bytesWritten + memory.Length);
            _headerWritten = true;
            if (_sink is not null || _segmentReady is not null)
                Deliver(CreateInitializationSegmentCopy(offset));
        }
        catch (Exception error)
        {
            MarkFaulted(error);
            _pending.Clear();
            throw;
        }
    }

    private async ValueTask EnsureHeaderAsync(CancellationToken cancellationToken)
    {
        if (_headerWritten)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritable();
        LockTracks();
        var bytes = InitializationSegmentWriter.Serialize(TrackList);
        var owner = RentInitializationBuffer(bytes.Length);
        bytes.CopyTo(owner.Memory.Span);
        _initializationSegmentOwner = owner;
        _initializationSegmentLength = bytes.Length;
        var memory = owner.Memory.Slice(0, bytes.Length);
        var offset = _bytesWritten;
        try
        {
            await Output.WriteAsync(memory, cancellationToken).ConfigureAwait(false);
            _bytesWritten = checked(_bytesWritten + memory.Length);
            _headerWritten = true;
            if (_sink is not null || _segmentReady is not null)
                await DeliverAsync(CreateInitializationSegmentCopy(offset), cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            MarkFaulted(error);
            _pending.Clear();
            throw;
        }
    }

    protected override void OnDisposing()
    {
        _pending.Clear();
        var owner = Interlocked.Exchange(ref _initializationSegmentOwner, null);
        _initializationSegmentLength = 0;
        owner?.Dispose();
        base.OnDisposing();
    }

    public override void WriteSample(TrackId track, ReadOnlySpan<byte> data,
        long pts, long dts, SampleFlags flags = SampleFlags.None, int? duration = null)
    {
        EnsureTrack(track);
        MapTimestamps(track, ref pts, ref dts);
        ResolveSubtitleOverlap(track, ref pts, ref dts, ref duration);
        CorrectDecodeTime(track, ref pts, ref dts, Options.MaxDtsCorrection);
        ValidateSampleTiming(track, dts, duration);
        ValidateSamplePayload(track, data);
        _pending.EnsureTracks(TrackList.Count);
        if (BreaksExplicitTiming(track, dts))
            FlushFragment();
        _pending.ResolvePreviousDuration(track, dts);
        if (_boundaryPolicy.ShouldFlush(_pending, TrackList, track, dts, flags))
            FlushFragment();
        if (data.Length > Options.MaxFragmentBytes - _pending.PayloadBytes ||
            _pending.SampleCount >= Options.MaxFragmentSamples)
            throw FragmentLimitExceeded();
        EnsureHeader();
        _pending.Add(track, data, pts, dts, flags, duration);
        RecordDecodeTime(track, dts, duration);
    }

    public override async ValueTask WriteSampleAsync(TrackId track, ReadOnlyMemory<byte> data,
        long pts, long dts, SampleFlags flags = SampleFlags.None,
        CancellationToken cancellationToken = default, int? duration = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureTrack(track);
        MapTimestamps(track, ref pts, ref dts);
        ResolveSubtitleOverlap(track, ref pts, ref dts, ref duration);
        CorrectDecodeTime(track, ref pts, ref dts, Options.MaxDtsCorrection);
        ValidateSampleTiming(track, dts, duration);
        ValidateSamplePayload(track, data.Span);
        _pending.EnsureTracks(TrackList.Count);
        if (BreaksExplicitTiming(track, dts))
            await FlushFragmentAsync(cancellationToken).ConfigureAwait(false);
        _pending.ResolvePreviousDuration(track, dts);
        if (_boundaryPolicy.ShouldFlush(_pending, TrackList, track, dts, flags))
            await FlushFragmentAsync(cancellationToken).ConfigureAwait(false);
        if (data.Length > Options.MaxFragmentBytes - _pending.PayloadBytes ||
            _pending.SampleCount >= Options.MaxFragmentSamples)
            throw FragmentLimitExceeded();
        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);
        _pending.Add(track, data.Span, pts, dts, flags, duration);
        RecordDecodeTime(track, dts, duration);
    }

    public override void WriteSampleBorrowed(TrackId track, ReadOnlyMemory<byte> data,
        long pts, long dts, SampleFlags flags = SampleFlags.None, int? duration = null)
    {
        EnsureTrack(track);
        MapTimestamps(track, ref pts, ref dts);
        ResolveSubtitleOverlap(track, ref pts, ref dts, ref duration);
        CorrectDecodeTime(track, ref pts, ref dts, Options.MaxDtsCorrection);
        ValidateSampleTiming(track, dts, duration);
        ValidateSamplePayload(track, data.Span);
        _pending.EnsureTracks(TrackList.Count);
        if (BreaksExplicitTiming(track, dts))
            FlushFragment();
        _pending.ResolvePreviousDuration(track, dts);
        if (_boundaryPolicy.ShouldFlush(_pending, TrackList, track, dts, flags))
            FlushFragment();
        if (data.Length > Options.MaxFragmentBytes - _pending.PayloadBytes ||
            _pending.SampleCount >= Options.MaxFragmentSamples)
            throw FragmentLimitExceeded();
        EnsureHeader();
        _pending.AddBorrowed(track, data, pts, dts, flags, duration);
        RecordDecodeTime(track, dts, duration);
    }

    public override async ValueTask WriteSampleBorrowedAsync(TrackId track,
        ReadOnlyMemory<byte> data, long pts, long dts,
        SampleFlags flags = SampleFlags.None,
        CancellationToken cancellationToken = default, int? duration = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureTrack(track);
        MapTimestamps(track, ref pts, ref dts);
        ResolveSubtitleOverlap(track, ref pts, ref dts, ref duration);
        CorrectDecodeTime(track, ref pts, ref dts, Options.MaxDtsCorrection);
        ValidateSampleTiming(track, dts, duration);
        ValidateSamplePayload(track, data.Span);
        _pending.EnsureTracks(TrackList.Count);
        if (BreaksExplicitTiming(track, dts))
            await FlushFragmentAsync(cancellationToken).ConfigureAwait(false);
        _pending.ResolvePreviousDuration(track, dts);
        if (_boundaryPolicy.ShouldFlush(_pending, TrackList, track, dts, flags))
            await FlushFragmentAsync(cancellationToken).ConfigureAwait(false);
        if (data.Length > Options.MaxFragmentBytes - _pending.PayloadBytes ||
            _pending.SampleCount >= Options.MaxFragmentSamples)
            throw FragmentLimitExceeded();
        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);
        _pending.AddBorrowed(track, data, pts, dts, flags, duration);
        RecordDecodeTime(track, dts, duration);
    }

    public override void Complete()
    {
        if (IsCompleted)
            return;
        EnsureHeader();
        FlushFragment();
        if (Options.WriteRandomAccessIndex)
        {
            Fmp4Segment? segment = null;
            try
            {
                var index = _randomAccess.Serialize();
                var offset = _bytesWritten;
                if (_sink is null && _segmentReady is null)
                {
                    Output.Write(index);
                }
                else
                {
                    segment = CreateIndexSegment(index, _sequence, offset);
                    Output.Write(segment.Data.Span);
                }
                _bytesWritten = checked(_bytesWritten + index.Length);
                if (segment is not null)
                    Deliver(segment);
            }
            catch (Exception error)
            {
                segment?.Dispose();
                MarkFaulted(error);
                throw;
            }
        }
        MarkCompleted();
    }

    public override async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (IsCompleted)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);
        await FlushFragmentAsync(cancellationToken).ConfigureAwait(false);
        if (Options.WriteRandomAccessIndex)
        {
            Fmp4Segment? segment = null;
            try
            {
                var index = _randomAccess.Serialize();
                var offset = _bytesWritten;
                if (_sink is null && _segmentReady is null)
                {
                    await Output.WriteAsync(index, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    segment = CreateIndexSegment(index, _sequence, offset);
                    await Output.WriteAsync(segment.Data, cancellationToken).ConfigureAwait(false);
                }
                _bytesWritten = checked(_bytesWritten + index.Length);
                if (segment is not null)
                    await DeliverAsync(segment, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                segment?.Dispose();
                MarkFaulted(error);
                throw;
            }
        }
        MarkCompleted();
    }

    private Fmp4Segment CreateIndexSegment(byte[] index, uint sequence, long offset)
    {
        var segment = Fmp4Segment.Rent(
            _bufferPool, index.Length, Fmp4SegmentKind.Index, sequence, offset);
        try
        {
            index.CopyTo(segment.WritableSpan);
            return segment;
        }
        catch
        {
            segment.Dispose();
            throw;
        }
    }

    public void FlushFragment()
    {
        EnsureWritable();
        var prepared = PrepareFragment();
        if (prepared is null)
            return;
        try
        {
            WritePrepared(prepared);
            Commit(prepared);
            if (prepared.Segment is { } segment)
                Deliver(segment);
        }
        catch (Exception error)
        {
            prepared.Segment?.Dispose();
            MarkFaulted(error);
            _pending.Clear();
            throw;
        }
    }

    public async ValueTask FlushFragmentAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritable();
        var prepared = PrepareFragment();
        if (prepared is null)
            return;
        try
        {
            await WritePreparedAsync(prepared, cancellationToken).ConfigureAwait(false);
            Commit(prepared);
            if (prepared.Segment is { } segment)
                await DeliverAsync(segment, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            prepared.Segment?.Dispose();
            MarkFaulted(error);
            _pending.Clear();
            throw;
        }
    }

    private void WritePrepared(PreparedFragment prepared)
    {
        if (prepared.Segment is { } segment)
        {
            Output.Write(segment.Data.Span);
            return;
        }

        Output.Write(prepared.Prefix);
        Output.Write(prepared.Moof);
        Output.Write(prepared.MdatHeader);
        foreach (var samples in _pending.Tracks)
            foreach (var sample in samples)
                Output.Write(sample.Data);
    }

    private async ValueTask WritePreparedAsync(
        PreparedFragment prepared,
        CancellationToken cancellationToken)
    {
        if (prepared.Segment is { } segment)
        {
            await Output.WriteAsync(segment.Data, cancellationToken).ConfigureAwait(false);
            return;
        }

        await Output.WriteAsync(prepared.Prefix, cancellationToken).ConfigureAwait(false);
        await Output.WriteAsync(prepared.Moof, cancellationToken).ConfigureAwait(false);
        await Output.WriteAsync(prepared.MdatHeader, cancellationToken).ConfigureAwait(false);
        foreach (var samples in _pending.Tracks)
            foreach (var sample in samples)
                await Output.WriteAsync(sample.Memory, cancellationToken).ConfigureAwait(false);
    }

    private bool BreaksExplicitTiming(TrackId track, long dts)
    {
        var samples = _pending.GetTrack(track);
        if (samples.Count == 0 || !samples[^1].HasExplicitDuration)
            return false;
        var previous = samples[^1];
        if (dts == checked(previous.Dts + previous.Duration))
            return false;
        if (!Options.DurationFollowsDts)
            return true;
        previous.Duration = checked((int)(dts - previous.Dts));
        return false;
    }

    private static InvalidOperationException FragmentLimitExceeded()
    {
        return new InvalidOperationException(
            "Fragment buffer limit exceeded. " +
            "Flush the fragment or configure shorter fragment boundaries.");
    }

    private PreparedFragment? PrepareFragment()
    {
        if (!_pending.HasSamples)
            return null;

        _pending.FinalizeDurations();
        var sequence = _sequence;
        var moof = MediaFragmentWriter.SerializeMoof(
            TrackList, _pending.Tracks, sequence, out var payloadSize);
        var reference = SelectReferenceTrack();
        var referenceSamples = _pending.GetTrack(reference.Id);
        var earliest = long.MaxValue;
        var end = long.MinValue;
        foreach (var sample in referenceSamples)
        {
            if (sample.Pts < earliest)
                earliest = sample.Pts;
            var sampleEnd = checked(sample.Pts + sample.Duration);
            if (sampleEnd > end)
                end = sampleEnd;
        }

        var duration = end - earliest;
        var startsWithKeyFrame = reference is not VideoTrackInfo ||
            (referenceSamples[0].Flags & SampleFlags.KeyFrame) != 0;

        var styp = Options.WriteSegmentType
            ? FileTypeWriter.SerializeSegmentType()
            : Array.Empty<byte>();
        var index = Options.WriteSegmentIndex
            ? SegmentIndexWriter.Serialize(
                reference, referenceSamples, moof.Length + 8 + payloadSize)
            : Array.Empty<byte>();
        var prefix = new byte[checked(styp.Length + index.Length)];
        styp.CopyTo(prefix, 0);
        index.CopyTo(prefix, styp.Length);

        var mdatHeader = new byte[8];
        BigEndian.W32(mdatHeader, checked((uint)(8 + payloadSize)));
        BigEndian.W32(mdatHeader.AsSpan(4), BoxTypes.Mdat.Value);
        var totalLength = checked(prefix.Length + moof.Length + 8 + payloadSize);

        var segmentOffset = _bytesWritten;
        var moofOffset = checked(_bytesWritten + prefix.Length);
        var entries = new List<RandomAccessEntry>();
        if (Options.WriteRandomAccessIndex)
        {
            uint traf = 0;
            foreach (var track in TrackList)
            {
                var samples = _pending.GetTrack(track.Id);
                if (samples.Count == 0)
                    continue;
                traf++;
                if (track is VideoTrackInfo &&
                    (samples[0].Flags & SampleFlags.KeyFrame) == 0)
                    continue;
                entries.Add(new RandomAccessEntry(
                    track.Id.Value, samples[0].Pts, moofOffset, traf, 1));
            }
        }

        Fmp4Segment? segment = null;
        if (_sink is not null || _segmentReady is not null)
        {
            segment = Fmp4Segment.Rent(
                _bufferPool,
                totalLength,
                Fmp4SegmentKind.Media,
                sequence,
                segmentOffset,
                reference.Id,
                reference.TimeScale,
                earliest,
                duration,
                startsWithKeyFrame,
                _pending.SampleCount);
            try
            {
                var destination = segment.WritableSpan;
                prefix.CopyTo(destination);
                moof.CopyTo(destination.Slice(prefix.Length));
                mdatHeader.CopyTo(destination.Slice(prefix.Length + moof.Length));
                var position = prefix.Length + moof.Length + 8;
                foreach (var samples in _pending.Tracks)
                    foreach (var sample in samples)
                    {
                        sample.Data.CopyTo(destination.Slice(position));
                        position += sample.Data.Length;
                    }
            }
            catch
            {
                segment.Dispose();
                throw;
            }
        }

        return new PreparedFragment(
            prefix, moof, mdatHeader, segment, entries, totalLength);
    }

    private MediaTrackInfo SelectReferenceTrack()
    {
        MediaTrackInfo? first = null;
        foreach (var track in TrackList)
        {
            if (_pending.GetTrack(track.Id).Count == 0)
                continue;
            if (track is VideoTrackInfo)
                return track;
            first ??= track;
        }

        return first ?? throw new InvalidOperationException("Fragment has no samples.");
    }

    private void Commit(PreparedFragment prepared)
    {
        _sequence = checked(_sequence + 1);
        foreach (var entry in prepared.IndexEntries)
            _randomAccess.Add(entry.Track, entry.Time, entry.Offset, entry.Traf, entry.Sample);
        _pending.Clear();
        _bytesWritten = checked(_bytesWritten + prepared.TotalLength);
    }

    private void Deliver(Fmp4Segment segment)
    {
        var delivered = false;
        try
        {
            if (_sink is null)
            {
                DeliverSegment(_segmentReady, segment);
            }
            else
            {
                DeliverSegmentAsync(_sink, segment, CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
            delivered = true;
        }
        finally
        {
            if (!delivered || _segmentOwnership == Fmp4SegmentOwnership.Writer ||
                (_sink is null && _segmentReady is null))
                segment.Dispose();
        }
    }

    private async ValueTask DeliverAsync(Fmp4Segment segment, CancellationToken cancellationToken)
    {
        var delivered = false;
        try
        {
            if (_sink is null)
            {
                DeliverSegment(_segmentReady, segment);
            }
            else
            {
                await DeliverSegmentAsync(_sink, segment, cancellationToken).ConfigureAwait(false);
            }
            delivered = true;
        }
        finally
        {
            if (!delivered || _segmentOwnership == Fmp4SegmentOwnership.Writer ||
                (_sink is null && _segmentReady is null))
                segment.Dispose();
        }
    }

    private sealed record PreparedFragment(
        byte[] Prefix,
        byte[] Moof,
        byte[] MdatHeader,
        Fmp4Segment? Segment,
        IReadOnlyList<RandomAccessEntry> IndexEntries,
        int TotalLength);

    private readonly record struct RandomAccessEntry(
        uint Track, long Time, long Offset, uint Traf, uint Sample);
}
