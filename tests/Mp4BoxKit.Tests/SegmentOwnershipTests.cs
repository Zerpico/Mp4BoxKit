using System.Buffers;
using Xunit;

namespace Mp4BoxKit.Tests;

public sealed class SegmentOwnershipTests
{
    [Fact]
    public void WriterOwnershipReturnsPooledBufferAfterCallback()
    {
        var pool = new TrackingMemoryPool();
        var options = new Mp4FragmentedWriterOptions
        {
            FragmentBoundary = Fmp4FragmentBoundary.Manual,
            SegmentBufferPool = pool
        };
        Fmp4Segment? media = null;
        byte[]? delivered = null;
        using var output = new MemoryStream();
        using (var writer = new Mp4FragmentedWriter(
            new StreamMp4Output(output),
            segment =>
            {
                if (segment.Kind != Fmp4SegmentKind.Media)
                    return;
                media = segment;
                delivered = segment.Data.ToArray();
            },
            options))
        {
            var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));
            writer.WriteSample(track, new byte[] { 1, 2, 65 }, 0, 0, duration: 1000);
            writer.FlushFragment();
        }

        Assert.NotNull(media);
        Assert.NotNull(delivered);
        Assert.NotEmpty(delivered);
        Assert.Throws<ObjectDisposedException>(() => _ = media!.Data);
        Assert.True(pool.Rented > 0);
        Assert.Equal(pool.Rented, pool.Returned);
    }

    [Fact]
    public void ConsumerOwnershipKeepsSegmentsAliveUntilDisposed()
    {
        var pool = new TrackingMemoryPool();
        var options = new Mp4FragmentedWriterOptions
        {
            FragmentBoundary = Fmp4FragmentBoundary.Manual,
            SegmentBufferPool = pool,
            SegmentOwnership = Fmp4SegmentOwnership.Consumer
        };
        var segments = new List<Fmp4Segment>();
        var contents = new List<byte[]>();
        using var output = new MemoryStream();
        using (var writer = new Mp4FragmentedWriter(
            new StreamMp4Output(output),
            segment =>
            {
                segments.Add(segment);
                contents.Add(segment.Data.ToArray());
            },
            options))
        {
            var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));
            writer.WriteSample(track, new byte[] { 1, 2, 65 }, 0, 0, duration: 1000);
            writer.FlushFragment();
        }

        Assert.Contains(segments, segment => segment.Kind == Fmp4SegmentKind.Initialization);
        Assert.Contains(segments, segment => segment.Kind == Fmp4SegmentKind.Media);
        Assert.Equal(segments.Count, contents.Count);
        for (var i = 0; i < segments.Count; i++)
        {
            Assert.Equal(contents[i], segments[i].Data.ToArray());
            segments[i].Dispose();
            Assert.Throws<ObjectDisposedException>(() => _ = segments[i].Data);
            segments[i].Dispose();
        }

        Assert.True(pool.Rented > 0);
        Assert.Equal(pool.Rented, pool.Returned);
    }

    [Fact]
    public void WriterReturnsBufferWhenCallbackThrows()
    {
        var pool = new TrackingMemoryPool();
        var options = new Mp4FragmentedWriterOptions
        {
            FragmentBoundary = Fmp4FragmentBoundary.Manual,
            SegmentBufferPool = pool
        };
        var writer = new Mp4FragmentedWriter(_ => throw new IOException("delivery failed"), options);
        var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));

        Assert.Throws<IOException>(() =>
            writer.WriteSample(track, new byte[] { 1, 2, 65 }, 0, 0, duration: 1000));

        writer.Dispose();
        Assert.True(pool.Rented > 0);
        Assert.Equal(pool.Rented, pool.Returned);
    }

    [Fact]
    public async Task ConsumerSinkReceivesAllSegmentKindsAndDisposesThem()
    {
        var pool = new TrackingMemoryPool();
        var options = new Mp4FragmentedWriterOptions
        {
            FragmentBoundary = Fmp4FragmentBoundary.Manual,
            SegmentBufferPool = pool,
            SegmentOwnership = Fmp4SegmentOwnership.Consumer,
            WriteSegmentIndex = true,
            WriteRandomAccessIndex = true
        };
        var sink = new RecordingSink();
        using var output = new MemoryStream();
        await using (var writer = new Mp4FragmentedWriter(
            new StreamMp4Output(output),
            sink,
            options))
        {
            var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));
            await writer.WriteSampleAsync(track, new byte[] { 0, 1, 65 }, 0, 0, duration: 1000);
            await writer.FlushFragmentAsync();
            await writer.CompleteAsync();
        }

        Assert.Equal(
            new[] { Fmp4SegmentKind.Initialization, Fmp4SegmentKind.Media, Fmp4SegmentKind.Index },
            sink.Segments.Select(segment => segment.Kind));
        var concatenated = sink.Segments.SelectMany(segment => segment.Data.ToArray()).ToArray();
        Assert.Equal(output.ToArray(), concatenated);
        foreach (var segment in sink.Segments)
        {
            segment.Dispose();
            segment.Dispose();
        }

        Assert.True(pool.Rented > 0);
        Assert.Equal(pool.Rented, pool.Returned);
    }

    [Fact]
    public async Task SinkWithoutOptionsUsesWriterOwnershipAndReleasesBuffers()
    {
        var sink = new RecordingSink();
        await using (var writer = new Mp4FragmentedWriter(sink))
        {
            var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));
            await writer.WriteSampleAsync(track, new byte[] { 0, 1, 65 }, 0, 0, duration: 1000);
            await writer.FlushFragmentAsync();
        }

        Assert.Contains(sink.Segments, segment => segment.Kind == Fmp4SegmentKind.Media);
        Assert.All(sink.Segments, segment =>
            Assert.Throws<ObjectDisposedException>(() => _ = segment.Data));
    }

    [Fact]
    public void InitializationSegmentPropertyIsBorrowedFromWriter()
    {
        using var output = new MemoryStream();
        var writer = new Mp4FragmentedWriter(new StreamMp4Output(output));
        var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));
        writer.WriteSample(track, new byte[] { 1, 2, 65 }, 0, 0, duration: 1000);
        writer.FlushFragment();
        var init = writer.InitializationSegment.ToArray();
        Assert.NotEmpty(init);

        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = writer.InitializationSegment);
        Assert.NotEmpty(init);
    }

    [Fact]
    public void WriterDisposeIsIdempotentAndReleasesInitBuffer()
    {
        var pool = new TrackingMemoryPool();
        using var output = new MemoryStream();
        var writer = new Mp4FragmentedWriter(
            new StreamMp4Output(output),
            new Mp4FragmentedWriterOptions
            {
                FragmentBoundary = Fmp4FragmentBoundary.Manual,
                SegmentBufferPool = pool
            });
        var track = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g));
        writer.WriteSample(track, new byte[] { 1, 2, 65 }, 0, 0, duration: 1000);
        writer.FlushFragment();

        writer.Dispose();
        writer.Dispose();

        Assert.True(pool.Rented > 0);
        Assert.Equal(pool.Rented, pool.Returned);
    }

    private sealed class RecordingSink : IFmp4SegmentSink
    {
        public List<Fmp4Segment> Segments { get; } = new();

        public ValueTask WriteAsync(Fmp4Segment segment, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Segments.Add(segment);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingMemoryPool : MemoryPool<byte>
    {
        private int _rented;
        private int _returned;

        public int Rented => Volatile.Read(ref _rented);
        public int Returned => Volatile.Read(ref _returned);
        public override int MaxBufferSize => int.MaxValue;

        protected override void Dispose(bool disposing)
        {
        }

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            if (minBufferSize == 0 || minBufferSize < -1)
                throw new ArgumentOutOfRangeException(nameof(minBufferSize));
            Interlocked.Increment(ref _rented);
            return new TrackingOwner(this, new byte[Math.Max(1, minBufferSize)]);
        }

        private sealed class TrackingOwner(TrackingMemoryPool pool, byte[] buffer) : IMemoryOwner<byte>
        {
            private int _disposed;

            public Memory<byte> Memory => buffer;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Increment(ref pool._returned);
            }
        }
    }
}
