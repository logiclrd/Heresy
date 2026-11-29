using System;
using System.Collections.Generic;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// A detached checkpoint for the shared Script Pattern/Sequence editor.
/// The editable canonical source is distinct from the source in the song.
/// Selection is metadata, not a reason to record or branch history.
/// The owning session must guard the document revision before edits/replay.
/// </summary>
public sealed class ScriptEditorHistoryState
{
    public readonly record struct TextSelection(int Caret, int Start, int Length);

    public readonly record struct PatternLayout(
        int Rows, int Channels, int MinorHighlightRows, int MajorHighlightRows);

    private readonly SongDocument _document;
    private readonly SongObject _target;

    public string Buffer { get; }
    public string AppliedSource { get; }
    public TextSelection Selection { get; }
    public PatternLayout? Layout { get; }
    public ObjectId? RootSequenceId { get; }

    public bool HasUnsavedSource => Buffer != AppliedSource;

    private ScriptEditorHistoryState(SongDocument document, SongObject target,
        string buffer, string appliedSource, TextSelection selection,
        PatternLayout? layout, ObjectId? rootSequenceId)
    {
        _document = document;
        _target = target;
        Buffer = buffer;
        AppliedSource = appliedSource;
        Selection = selection;
        Layout = layout;
        RootSequenceId = rootSequenceId;
    }

    public static ScriptEditorHistoryState Capture(DocumentWorkspace workspace,
        SongObject target, string buffer, TextSelection selection)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(buffer);
        if (selection.Caret < 0 || selection.Caret > buffer.Length
            || selection.Start < 0 || selection.Start > buffer.Length
            || selection.Length < 0 || selection.Length > buffer.Length - selection.Start)
            throw new ArgumentOutOfRangeException(nameof(selection));

        SongDocument document = workspace.Document;
        VerifyTarget(document, target);
        return target switch
        {
            ScriptPatternDefinition pattern => new(document, target, buffer,
                pattern.Source, selection, ReadLayout(pattern), null),
            ScriptSequenceDefinition sequence => new(document, target, buffer,
                sequence.Source, selection, null, document.RootSequenceId),
            _ => throw new ArgumentException(
                "Expected a Script Pattern or Script Sequence.", nameof(target)),
        };
    }

    public bool SameContent(ScriptEditorHistoryState other)
        => ReferenceEquals(_document, other._document)
            && ReferenceEquals(_target, other._target)
            && Buffer == other.Buffer && AppliedSource == other.AppliedSource
            && Layout == other.Layout && RootSequenceId == other.RootSequenceId;

    public static IEqualityComparer<ScriptEditorHistoryState> Comparer { get; }
        = new ContentComparer();

    /// <summary>
    /// Restore only the historical song fields, never apply the editable
    /// buffer. The host projects Buffer and Selection separately. Restore
    /// in place and publish one coherent audio/document revision if any
    /// authored field changed. Historical source can contain diagnostics:
    /// Pattern/Sequence source saving does not require compilation.
    /// </summary>
    public bool RestoreAuthored(DocumentWorkspace workspace, SongObject target)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(target);
        SongDocument document = workspace.Document;
        if (!ReferenceEquals(document, _document) || !ReferenceEquals(target, _target))
            throw new InvalidOperationException("The script history belongs to another editor target.");
        VerifyTarget(document, target);

        if (target is ScriptPatternDefinition pattern && Layout is PatternLayout layout)
        {
            if (pattern.Source == AppliedSource && ReadLayout(pattern) == layout)
                return false;

            // Layout values were captured from the same live object; its
            // dimensions are already validated by the Core setters.
            pattern.Source = AppliedSource;
            pattern.RowCount = layout.Rows;
            pattern.ChannelCount = layout.Channels;
            pattern.MinorHighlightRows = layout.MinorHighlightRows;
            pattern.MajorHighlightRows = layout.MajorHighlightRows;
        }
        else if (target is ScriptSequenceDefinition sequence
            && RootSequenceId is ObjectId root)
        {
            if (sequence.Source == AppliedSource && document.RootSequenceId == root)
                return false;

            sequence.Source = AppliedSource;
            // Preserve the exact previous root, including None or another
            // Sequence. This is not the "set this Sequence as root" command.
            document.RootSequenceId = root;
        }
        else
            throw new InvalidOperationException("The script checkpoint does not match its target.");

        document.MarkChanged(affectsAudio: true);
        return true;
    }

    private static PatternLayout ReadLayout(ScriptPatternDefinition pattern)
        => new(pattern.RowCount, pattern.ChannelCount,
            pattern.MinorHighlightRows, pattern.MajorHighlightRows);

    private static void VerifyTarget(SongDocument document, SongObject target)
    {
        if (!document.TryGet(target.Id, out SongObject? live) || !ReferenceEquals(live, target))
            throw new InvalidOperationException("The script object is not part of the active song document.");
    }

    private sealed class ContentComparer : IEqualityComparer<ScriptEditorHistoryState>
    {
        public bool Equals(ScriptEditorHistoryState? x, ScriptEditorHistoryState? y)
            => ReferenceEquals(x, y) || (x is not null && y is not null && x.SameContent(y));

        public int GetHashCode(ScriptEditorHistoryState state)
            => HashCode.Combine(state._document, state._target, state.Buffer,
                state.AppliedSource, state.Layout, state.RootSequenceId);
    }
}
