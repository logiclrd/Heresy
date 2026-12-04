using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// Detached authored checkpoint for one Pattern editing context. Sequence
/// contexts can edit multiple distinct live Patterns, including repeated
/// occurrences of the same object and segments with no displayed rows.
/// Capture each object exactly once, not just the visible rectangle.
/// The owning editor session must guard document revision before edits,
/// capture and replay. Cursor/selection and toolbar preferences are external
/// metadata, not part of authored equality.
/// </summary>
public sealed class PatternHistoryState
{
    public readonly record struct ChangedCell(DataPatternDefinition Pattern, int Row, int Channel);
    public sealed record ReplayChanges(bool RequiresGridRebuild, IReadOnlyList<ChangedCell> Cells);
    private readonly SongDocument _document;
    private readonly PatternEditorContext _context;
    private readonly PatternState[] _patterns;

    private sealed record Cell(int Row, int Channel, PatternNoteEntry? Note,
        ObjectId Source, double? Volume, PatternEffect[] Effects)
    {
        public static Cell Capture(int row, int channel, PatternCell cell)
            => new(row, channel, cell.Note, cell.SourceId, cell.Volume, cell.Effects.ToArray());

        public bool SameContent(Cell other)
            => Row == other.Row && Channel == other.Channel
                && Equals(Note, other.Note) && Source == other.Source && Volume == other.Volume
                && Effects.SequenceEqual(other.Effects);

        public PatternCell Materialize()
        {
            PatternCell result = new() { Note = Note, SourceId = Source, Volume = Volume };
            result.Effects.AddRange(Effects);
            return result;
        }
    }

    private sealed record Placement(SongTreeObject Node, string Name);

    private sealed class PatternState
    {
        public DataPatternDefinition Target { get; }
        public string Name { get; }
        public int Rows { get; }
        public int Channels { get; }
        public int Minor { get; }
        public int Major { get; }
        public Cell[] Cells { get; }
        public Placement[] Placements { get; }

        public PatternState(SongDocument document, DataPatternDefinition pattern)
        {
            Target = pattern;
            Name = pattern.Name;
            Rows = pattern.RowCount;
            Channels = pattern.ChannelCount;
            Minor = pattern.MinorHighlightRows;
            Major = pattern.MajorHighlightRows;
            Cells = pattern.Grid.EnumerateNonEmptyCells()
                .Select(cell => Cell.Capture(cell.Row, cell.Channel, cell.Cell)).ToArray();
            Placements = TreePlacements(document.Root, pattern.Id)
                .Select(node => new Placement(node, node.Name)).ToArray();
        }

        public bool SameAudio(PatternState other)
            => Rows == other.Rows && Channels == other.Channels
                && Minor == other.Minor && Major == other.Major
                && Cells.Length == other.Cells.Length
                && Cells.Zip(other.Cells).All(pair => pair.First.SameContent(pair.Second));

        public bool SameContent(PatternState other)
            => ReferenceEquals(Target, other.Target) && Name == other.Name
                && Placements.SequenceEqual(other.Placements) && SameAudio(other);

        public bool SamePlacementIdentities(PatternState other)
            => Placements.Length == other.Placements.Length
                && Placements.Zip(other.Placements).All(pair =>
                    ReferenceEquals(pair.First.Node, pair.Second.Node));

        public bool RequiresGridRebuild(PatternState current)
            => Rows != current.Rows || Channels != current.Channels
                || Minor != current.Minor || Major != current.Major || Name != current.Name;

        // Both arrays are row-major sparse snapshots. Merge the streams
        // instead of replacing every cell (or allocating a dense diff).
        public (int Row, int Channel, PatternCell? Value)[] PrepareChanges(PatternState current)
        {
            List<(int Row, int Channel, PatternCell? Value)> changes = [];
            int i = 0, j = 0;
            while (i < Cells.Length || j < current.Cells.Length)
            {
                Cell? desired = i < Cells.Length ? Cells[i] : null;
                Cell? previous = j < current.Cells.Length ? current.Cells[j] : null;
                int comparison = desired is null ? 1 : previous is null ? -1
                    : desired.Row != previous.Row ? desired.Row.CompareTo(previous.Row)
                    : desired.Channel.CompareTo(previous.Channel);
                if (comparison < 0)
                {
                    changes.Add((desired!.Row, desired.Channel, desired.Materialize()));
                    i++;
                }
                else if (comparison > 0)
                {
                    changes.Add((previous!.Row, previous.Channel, null));
                    j++;
                }
                else
                {
                    if (!desired!.SameContent(previous!))
                        changes.Add((desired.Row, desired.Channel, desired.Materialize()));
                    i++;
                    j++;
                }
            }
            return changes.ToArray();
        }

        // Preserve untouched cell identities and grid subscriptions.
        // Resize itself drops entries outside the restored dimensions.
        public void Restore((int Row, int Channel, PatternCell? Value)[] prepared)
        {
            Target.RowCount = Rows;
            Target.ChannelCount = Channels;
            Target.MinorHighlightRows = Minor;
            Target.MajorHighlightRows = Major;
            foreach (var cell in prepared)
                if (cell.Row < Rows && cell.Channel < Channels)
                    Target.Grid[cell.Row, cell.Channel] = cell.Value;
            Target.Name = Name;
            foreach (Placement placement in Placements)
                placement.Node.Name = placement.Name;
        }
    }

    private PatternHistoryState(DocumentWorkspace workspace, PatternEditorContext context)
    {
        _document = workspace.Document;
        _context = context;
        _patterns = context.Segments.Select(segment => segment.Pattern)
            .OfType<DataPatternDefinition>()
            .Distinct<DataPatternDefinition>(ReferenceEqualityComparer.Instance)
            .OrderBy(pattern => pattern.Id.Value)
            .Select(pattern =>
            {
                VerifyAttached(_document, pattern);
                return new PatternState(_document, pattern);
            }).ToArray();
    }

    public static PatternHistoryState Capture(DocumentWorkspace workspace, PatternEditorContext context)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(context);
        return new(workspace, context);
    }

    private static void VerifyAttached(SongDocument document, DataPatternDefinition pattern)
    {
        if (!document.TryGet(pattern.Id, out SongObject? live) || !ReferenceEquals(live, pattern))
            throw new InvalidOperationException("A Pattern in this history is no longer part of the active song.");
    }

    private static IEnumerable<SongTreeObject> TreePlacements(SongTreeFolder folder, ObjectId id)
    {
        foreach (SongTreeNode child in folder.Children)
        {
            if (child is SongTreeObject obj && obj.ObjectId == id)
                yield return obj;
            else if (child is SongTreeFolder nested)
                foreach (var placement in TreePlacements(nested, id))
                    yield return placement;
        }
    }

    private bool SameScope(PatternHistoryState other)
        => ReferenceEquals(_document, other._document)
            && ReferenceEquals(_context, other._context)
            && _patterns.Length == other._patterns.Length
            && _patterns.Zip(other._patterns).All(pair => ReferenceEquals(pair.First.Target, pair.Second.Target));

    public bool SameContent(PatternHistoryState other)
        => SameScope(other)
            && _patterns.Zip(other._patterns).All(pair => pair.First.SameContent(pair.Second));

    /// <summary>
    /// Restore an entire adjacent checkpoint in place and publish one
    /// normal document change. Validate every target and tree occurrence
    /// before touching any Pattern. Rename-only replay is non-audio;
    /// grid/layout replay follows PatternDocumentEditor's audio semantics.
    /// The caller rebuilds its context projection after this succeeds.
    /// </summary>
    public bool Restore(DocumentWorkspace workspace, PatternEditorContext context)
        => Restore(workspace, context, out _);

    public bool Restore(DocumentWorkspace workspace, PatternEditorContext context, out ReplayChanges replay)
    {
        replay = new(false, Array.Empty<ChangedCell>());
        if (!ReferenceEquals(workspace.Document, _document) || !ReferenceEquals(context, _context))
            throw new InvalidOperationException("The Pattern history belongs to a different editor context or song.");
        PatternHistoryState current = Capture(workspace, context);
        if (!SameScope(current) || !_patterns.Zip(current._patterns)
            .All(pair => pair.First.SamePlacementIdentities(pair.Second)))
            throw new InvalidOperationException("The Pattern history's objects or tree placements changed.");
        if (SameContent(current)) return false;

        var changes = _patterns.Zip(current._patterns)
            .Where(pair => !pair.First.SameContent(pair.Second))
            .Select(pair => (Desired: pair.First, Current: pair.Second,
                Prepared: pair.First.PrepareChanges(pair.Second))).ToArray();
        bool audio = changes.Any(change => !change.Desired.SameAudio(change.Current));
        replay = new(changes.Any(change => change.Desired.RequiresGridRebuild(change.Current)),
            changes.SelectMany(change => change.Prepared.Select(cell =>
                new ChangedCell(change.Desired.Target, cell.Row, cell.Channel))).ToArray());
        foreach (var change in changes)
            change.Desired.Restore(change.Prepared);
        _document.MarkDataPatternChanged(affectsAudio: audio);
        return true;
    }
}
