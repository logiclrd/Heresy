using System;

namespace Heresy.Render.Playback;

/// <summary>Cardinalities, not voice counts. Independent maxima of samples
/// need not represent one simultaneous collection state.</summary>
public readonly record struct PlaybackCollectionCounts(
    int PhysicalChannels, int TargetedVirtualChannels, int ScopedVirtualChannels,
    int PhysicalFilters, int TargetedVirtualFilters, int ScopedVirtualFilters,
    int GlobalVolumeSlides)
{
    public PlaybackCollectionCounts Max(PlaybackCollectionCounts other) => new(
        Math.Max(PhysicalChannels, other.PhysicalChannels),
        Math.Max(TargetedVirtualChannels, other.TargetedVirtualChannels),
        Math.Max(ScopedVirtualChannels, other.ScopedVirtualChannels),
        Math.Max(PhysicalFilters, other.PhysicalFilters),
        Math.Max(TargetedVirtualFilters, other.TargetedVirtualFilters),
        Math.Max(ScopedVirtualFilters, other.ScopedVirtualFilters),
        Math.Max(GlobalVolumeSlides, other.GlobalVolumeSlides));
}

/// <summary>Explicit same-producer diagnostic sampling only; not a
/// synchronized UI telemetry API.</summary>
public interface IPlaybackCollectionDiagnostics
{
    PlaybackCollectionCounts GetCollectionCounts();
}
