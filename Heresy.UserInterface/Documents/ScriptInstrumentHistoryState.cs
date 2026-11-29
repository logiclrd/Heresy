using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// Detached authored Script Instrument and all three editable expression
/// buffers. Selection and focus are metadata. Staged ordinary fields (NNA
/// fade and the tone form) remain host-owned drafts, not implicit commits.
/// The owning session must guard the document revision before edit/replay.
/// </summary>
public sealed class ScriptInstrumentHistoryState
{
    public readonly record struct ExpressionDraft(string Text, int Caret, int Start, int End)
    {
        internal void Validate()
        {
            ArgumentNullException.ThrowIfNull(Text);
            if (Caret < 0 || Caret > Text.Length || Start < 0 || Start > Text.Length
                || End < 0 || End > Text.Length)
                throw new ArgumentOutOfRangeException(nameof(Caret), "Selection is outside the expression.");
        }
    }

    public readonly record struct ExpressionBuffers(
        ExpressionDraft Selector, ExpressionDraft Pitch, ExpressionDraft Nna);

    public enum EditorField
    {
        Selector, Pitch, Nna, NnaFade, ToneList, ToneSource, ToneRatio,
        ToneNna, ToneNnaFade, ToneVolumeEnvelope, TonePitchEnvelope,
        TonePanningEnvelope, ToneFilterEnvelope, ToneFilter,
    }

    public readonly record struct Location(EditorField Field, int? SelectedTone = null);

    private readonly SongDocument _document;
    private readonly ScriptInstrumentDefinition _target;
    private readonly ToneSpecification[] _tones;
    private readonly Dictionary<FilterDefinition, FilterDependency> _filters =
        new(ReferenceEqualityComparer.Instance);
    private sealed record FilterDependency(SongObject? Stored, FilterDefinitionHistoryState State);

    public ExpressionBuffers Buffers { get; }
    public Location Focus { get; }
    public string AppliedSelector { get; }
    public string AppliedPitch { get; }
    public string AppliedNna { get; }
    public TimeSpan NnaFadeDuration { get; }
    public int ToneCount => _tones.Length;
    public bool ExpressionsDirty => Buffers.Selector.Text != AppliedSelector
        || Buffers.Pitch.Text != AppliedPitch;
    public bool NnaExpressionDirty => Buffers.Nna.Text != AppliedNna;

    private ScriptInstrumentHistoryState(DocumentWorkspace workspace,
        ScriptInstrumentDefinition target, ExpressionBuffers buffers, Location focus)
    {
        _document = workspace.Document;
        _target = target;
        VerifyTarget(workspace, target);
        buffers.Selector.Validate();
        buffers.Pitch.Validate();
        buffers.Nna.Validate();
        Buffers = buffers;
        Focus = focus;
        AppliedSelector = target.Source;
        AppliedPitch = target.PitchExpression;
        AppliedNna = target.NnaExpression;
        NnaFadeDuration = target.NnaFadeDuration;
        _tones = target.ToneSpecifications.Select(CloneTone).ToArray();
        foreach (ToneSpecification tone in _tones)
        {
            if (tone.FilterConfiguration is not FilterInstance use
                || _filters.ContainsKey(use.Definition)) continue;
            _document.TryGet(use.DefinitionId, out SongObject? stored);
            _filters.Add(use.Definition, new(stored, FilterDefinitionHistoryState.Capture(use.Definition)));
        }
    }

    public static ScriptInstrumentHistoryState Capture(DocumentWorkspace workspace,
        ScriptInstrumentDefinition target, ExpressionBuffers buffers, Location focus)
        => new(workspace, target, buffers, focus);

    private void VerifyTarget(DocumentWorkspace workspace, ScriptInstrumentDefinition target)
    {
        if (!ReferenceEquals(_document, workspace.Document) || !ReferenceEquals(target, _target)
            || !_document.TryGet(target.Id, out SongObject? stored) || !ReferenceEquals(stored, target))
            throw new InvalidOperationException("The historical Script Instrument is no longer current.");
    }

    private void VerifyDependencies()
    {
        foreach (var pair in _filters)
        {
            _document.TryGet(pair.Key.Id, out SongObject? stored);
            if (!ReferenceEquals(stored, pair.Value.Stored)
                || !pair.Value.State.SameContent(FilterDefinitionHistoryState.Capture(pair.Key)))
                throw new InvalidOperationException("A shared Filter changed outside this Script Instrument history.");
        }
    }

    public bool SameContent(ScriptInstrumentHistoryState other)
        => SameAuthored(other)
            && Buffers.Selector.Text == other.Buffers.Selector.Text
            && Buffers.Pitch.Text == other.Buffers.Pitch.Text
            && Buffers.Nna.Text == other.Buffers.Nna.Text;

    private bool SameAuthored(ScriptInstrumentHistoryState other)
        => ReferenceEquals(_document, other._document) && ReferenceEquals(_target, other._target)
            && AppliedSelector == other.AppliedSelector && AppliedPitch == other.AppliedPitch
            && AppliedNna == other.AppliedNna && NnaFadeDuration == other.NnaFadeDuration
            && SameTones(_tones, other._tones)
            && _filters.Count == other._filters.Count
            && _filters.All(pair => other._filters.TryGetValue(pair.Key, out var dependency)
                && ReferenceEquals(pair.Value.Stored, dependency.Stored)
                && pair.Value.State.SameContent(dependency.State));

    public static IEqualityComparer<ScriptInstrumentHistoryState> Comparer { get; } = new ContentComparer();

    /// <summary>
    /// Replay previously authored content in place, without applying any
    /// of the expression drafts. Historical missing references and dormant
    /// override blocks are preserved, not revalidated as new authoring.
    /// A draft-only step does not publish an audio/document revision.
    /// </summary>
    public bool RestoreAuthored(DocumentWorkspace workspace, ScriptInstrumentDefinition target)
    {
        VerifyTarget(workspace, target);
        VerifyDependencies();
        var current = Capture(workspace, target, Buffers, Focus);
        if (SameAuthored(current)) return false;
        // Keep the tone objects intact for expression-only replay and
        // retain unaffected positions when replaying a tone modification.
        // Prepare all copies before publishing any changes.
        ToneSpecification[]? replacement = null;
        if (!SameTones(_tones, current._tones))
        {
            replacement = new ToneSpecification[_tones.Length];
            for (int i = 0; i < replacement.Length; i++)
                replacement[i] = i < target.ToneSpecifications.Count
                    && SameTone(_tones[i], target.ToneSpecifications[i])
                    ? target.ToneSpecifications[i] : CloneTone(_tones[i]);
            target.ToneSpecifications.EnsureCapacity(replacement.Length);
        }
        target.Source = AppliedSelector;
        target.PitchExpression = AppliedPitch;
        target.NnaExpression = AppliedNna;
        target.NnaFadeDuration = NnaFadeDuration;
        if (replacement is not null)
        {
            target.ToneSpecifications.Clear();
            target.ToneSpecifications.AddRange(replacement);
        }
        _document.MarkChanged(affectsAudio: true);
        return true;
    }

    private static ToneSpecification CloneTone(ToneSpecification tone) => new()
    {
        SourceId = tone.SourceId,
        PitchMultiplier = tone.PitchMultiplier,
        Nna = tone.Nna,
        VolumeEnvelopeId = tone.VolumeEnvelopeId,
        PitchEnvelopeId = tone.PitchEnvelopeId,
        PanningEnvelopeId = tone.PanningEnvelopeId,
        FilterEnvelopeId = tone.FilterEnvelopeId,
        FilterConfiguration = tone.FilterConfiguration?.Clone(),
    };

    private static bool SameTones(ToneSpecification[] a, ToneSpecification[] b)
        => a.Length == b.Length && a.Zip(b).All(pair => SameTone(pair.First, pair.Second));

    private static bool SameTone(ToneSpecification a, ToneSpecification b)
        => a.SourceId == b.SourceId && a.PitchMultiplier.Equals(b.PitchMultiplier)
            && a.Nna == b.Nna && a.VolumeEnvelopeId == b.VolumeEnvelopeId
            && a.PitchEnvelopeId == b.PitchEnvelopeId && a.PanningEnvelopeId == b.PanningEnvelopeId
            && a.FilterEnvelopeId == b.FilterEnvelopeId && SameUse(a.FilterConfiguration, b.FilterConfiguration);

    private static bool SameUse(FilterInstance? a, FilterInstance? b)
        => a is null ? b is null : b is not null
            && ReferenceEquals(a.Definition, b.Definition) && a.HasSameHistoryOverrides(b);

    private sealed class ContentComparer : IEqualityComparer<ScriptInstrumentHistoryState>
    {
        public bool Equals(ScriptInstrumentHistoryState? a, ScriptInstrumentHistoryState? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.SameContent(b));
        public int GetHashCode(ScriptInstrumentHistoryState state) => 0;
    }
}
