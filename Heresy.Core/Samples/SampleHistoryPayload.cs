using System;

using Heresy.Core.Objects;

namespace Heresy.Core.Samples;

/// <summary>
/// Immutable audio/encoding ownership for one Sample in an authoring
/// checkpoint. Capturing and restoring share the exact decoded and encoded
/// buffers; no file or codec work is performed. Sample metadata belongs to
/// the enclosing song/editor checkpoint, not this payload.
/// </summary>
public sealed class SampleHistoryPayload
{
    private SampleHistoryPayload(ObjectId id, SamplePcmData pcm, PendingSampleAsset encoding)
    {
        Id = id;
        Pcm = pcm;
        Encoding = encoding;
    }

    public ObjectId Id { get; }
    public SamplePcmData Pcm { get; }
    public PendingSampleAsset Encoding { get; }

    public static SampleHistoryPayload Capture(SampleDefinition sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        SamplePcmData pcm = sample.PcmData
            ?? throw new InvalidOperationException(
                $"Sample '{sample.Name}' ({sample.Id}) has no decoded PCM.");
        PendingSampleAsset encoding = sample.RetainedEncoding ?? sample.PendingAsset
            ?? throw new InvalidOperationException(
                $"Sample '{sample.Name}' ({sample.Id}) has no retained encoding for history.");
        return new SampleHistoryPayload(sample.Id, pcm, encoding);
    }

    /// <summary>
    /// Restore the exact historical audio into a detached Sample definition
    /// of the same identity. Treat it as song-owned pending bytes: an older
    /// external path/archive entry may no longer contain this encoding.
    /// This never overwrites the filesystem or the checkpoint's buffers.
    /// </summary>
    public void RestoreInto(SampleDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Id != Id)
            throw new ArgumentException(
                "Cannot restore a Sample payload into a different object identity.",
                nameof(target));
        target.SetImportedData(Pcm, Encoding);
    }
}
