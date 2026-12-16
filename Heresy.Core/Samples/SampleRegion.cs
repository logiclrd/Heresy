using System;
using System.Text.Json.Serialization;

namespace Heresy.Core.Samples;

/// <summary>Authored asset-frame boundaries. Null end means the current asset end.
/// Resolution never rewrites authoring parameters (including after a file replacement).</summary>
public readonly record struct SampleRegion
{
    [JsonConstructor]
    public SampleRegion(long startFrame, long? endFrameExclusive)
    {
        if (startFrame < 0) throw new ArgumentOutOfRangeException(nameof(startFrame));
        if (endFrameExclusive is long end && end < startFrame) throw new ArgumentOutOfRangeException(nameof(endFrameExclusive));
        StartFrame = startFrame;
        EndFrameExclusive = endFrameExclusive;
    }

    public long StartFrame { get; }
    public long? EndFrameExclusive { get; }

    public (long StartFrame, long EndFrameExclusive) Resolve(long frameCount)
    {
        long start = Math.Clamp(StartFrame, 0, frameCount);
        long end = Math.Clamp(EndFrameExclusive ?? frameCount, start, frameCount);
        return (start, end);
    }

    /// <summary>Intersect authored loop with the region, in region-relative frames.</summary>
    public SampleLoop EffectiveLoop(SampleLoop loop, long frameCount)
    {
        var (start, end) = Resolve(frameCount);
        long first = Math.Max(start, loop.StartFrame);
        long last = Math.Min(end, loop.EndFrameExclusive);
        return loop.Mode == SampleLoopMode.None || first >= last
            ? new SampleLoop(SampleLoopMode.None, 0, 0)
            : new SampleLoop(loop.Mode, first - start, last - start);
    }
}
