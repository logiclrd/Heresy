using Heresy.Core.Samples;

namespace Heresy.UserInterface.SampleEditing;

public static class SampleRegionWaveformEditing
{
    public static (bool Loop, SampleLoopBoundary? Boundary) Hit(SampleRegion region,
        SampleLoop loop, long count, double width, double x, double tolerance, bool shift)
    {
        if (count <= 0) return (shift, null);
        var (start, end) = region.Resolve(count);
        bool sampleHit = SampleLoopWaveformEditing.TryHitBoundary(
            new SampleLoop(SampleLoopMode.Forward, start < count ? start : count - 1,
                end > start ? end : count), count, width, x, tolerance, out var sampleBoundary);
        bool loopHit = SampleLoopWaveformEditing.TryHitBoundary(loop,
            count, width, x, tolerance, out var loopBoundary);
        if (loopHit && (!sampleHit || shift)) return (true, loopBoundary);
        if (sampleHit) return (false, sampleBoundary);
        return (shift, null);
    }

    public static SampleRegion Edit(SampleRegion region, SampleLoopBoundary? boundary,
        long anchor, long frame, long count)
    {
        var (start, end) = region.Resolve(count);
        var current = new SampleLoop(SampleLoopMode.Forward,
            start < count ? start : count - 1, end > start ? end : count);
        var result = boundary is SampleLoopBoundary b
            ? SampleLoopWaveformEditing.MoveBoundary(current, b, frame, count)
            : SampleLoopWaveformEditing.SelectRange(current, anchor, frame, count);
        return new SampleRegion(result.StartFrame, result.EndFrameExclusive);
    }
}
