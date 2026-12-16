using System.Buffers;

namespace Mp4BoxKit;

/// <summary>Options for fragmented MP4 output and segment delivery.</summary>
public sealed class Mp4FragmentedWriterOptions
{
    /// <summary>
    /// Prefix each media segment with a single-reference sidx.
    /// Does not retain segment history.
    /// </summary>
    public bool WriteSegmentIndex { get; init; }

    /// <summary>
    /// Append mfra/tfra on Complete to output and, if supplied, the callback as
    /// an Index part. Offsets refer to the concatenation of initialization,
    /// media and index parts starting at byte zero. Retains metadata for the
    /// entire recording; intended for finite archives, not bounded-memory live
    /// delivery.
    /// </summary>
    public bool WriteRandomAccessIndex { get; init; }

    /// <summary>
    /// Maximum buffered fragment payload. Exceeding the limit rejects the
    /// sample before copying it.
    /// </summary>
    public long MaxFragmentBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Maximum buffered samples across all tracks in one fragment.</summary>
    public int MaxFragmentSamples { get; init; } = 100_000;

    /// <summary>
    /// Target fragment duration. When unset, video keyframes drive boundaries
    /// and non-video streams use a 2-second fallback.
    /// </summary>
    public TimeSpan? TargetFragmentDuration { get; init; }

    /// <summary>
    /// Prefix media segments with an ISO-BMFF <c>styp</c> box.
    /// Recommended for HLS/DASH; enabled by default.
    /// </summary>
    public bool WriteSegmentType { get; init; } = true;

    public Fmp4FragmentBoundary FragmentBoundary { get; init; }
        = Fmp4FragmentBoundary.EveryKeyFrame;

    /// <summary>Largest backward DTS step that is corrected instead of rejected </summary>
    public TimeSpan MaxDtsCorrection { get; init; }

    /// <summary>
    /// When true, a sample whose DTS differs from the end of the previous sample
    /// written with an explicit duration rewrites that duration to the actual DTS
    /// difference
    /// </summary>
    public bool DurationFollowsDts { get; init; }

    /// <summary>
    /// Pool used for delivered segment buffers. <c>null</c> uses
    /// <see cref="MemoryPool{T}.Shared"/>.
    /// </summary>
    public MemoryPool<byte>? SegmentBufferPool { get; init; }

    /// <summary>
    /// Who disposes delivered segments. The default lets the writer release
    /// pooled memory as soon as delivery returns.
    /// </summary>
    public Fmp4SegmentOwnership SegmentOwnership { get; init; }
        = Fmp4SegmentOwnership.Writer;
}
