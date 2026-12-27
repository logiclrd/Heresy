using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using AwesomeAssertions;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternSkipRealtimeEventOrderingTests
{
    [AvaloniaTest]
    public async Task KeydownAdvancesBeforeLiveAuditionCompletesAndOldRowTextInputCannotUndoIt()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Skip Test", rowCount: 8, channelCount: 1);
        ObjectId sampleId = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new SampleDefinition(
            sampleId, "Source", new ExternalAssetReference(
                Path.GetFullPath("skip-acceptance-not-loaded.wav"))));
        TaskCompletionSource playback = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bool auditionReached = false;
        long? inputTimestamp = null;
        PatternEditorControl editor = new(
            new Window(), workspace, pattern, () => { }, _ => { },
            liveAudition: new PatternLiveAuditionActions(ev =>
            {
                inputTimestamp = ev.InputTimestamp;
                auditionReached = true;
                return playback.Task;
            }));

        editor.SetInputSourceForTesting(sampleId);
        editor.SkipRowsForTesting.Should().Be(1);
        editor.CursorForTesting.Row.Should().Be(0);

        KeyEventArgs keyDown = new()
        {
            Key = Key.Z,
            PhysicalKey = PhysicalKey.Z,
            KeyModifiers = KeyModifiers.None,
        };
        long before = Stopwatch.GetTimestamp();
        Task action = editor.OnCellKeyDownAsync(0, 0, keyDown);
        long after = Stopwatch.GetTimestamp();
        try
        {
            auditionReached.Should().BeTrue(
                "the test must exercise the incomplete realtime playback await");
            action.IsCompleted.Should().BeFalse();
            Assert.That(inputTimestamp, Is.Not.Null);
            Assert.That(inputTimestamp!.Value, Is.InRange(before, after));
            pattern.Grid[0, 0]!.Note.Should().BeOfType<StartPatternNote>();
            editor.CursorForTesting.Row.Should().Be(1, "Skip is applied synchronously at note entry");
            keyDown.Handled.Should().BeTrue(
                "the key event must be consumed before the live-audio await");

            // Avalonia may deliver the old source cell's TextInput before
            // asynchronous audio acknowledgement finishes.
            TextInputEventArgs trailingText = new() { Text = "z" };
            editor.OnCellTextInput(0, 0, trailingText);
            trailingText.Handled.Should().BeTrue();
            editor.CursorForTesting.Row.Should().Be(1,
                "trailing text for the old row must never restore the cursor");
        }
        finally
        {
            // An intentionally red test must not strand its preview Task.
            playback.TrySetResult();
            await action;
        }
        editor.CursorForTesting.Row.Should().Be(1);
        editor.CursorForTesting.Field.Should().Be(PatternCellField.Note);
    }

    [AvaloniaTest]
    public async Task FourAndEightAreConsumedWithoutAuditionOrCursorMovementWhileScheduling()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Automatic", 8, 2);
        bool scheduling = true;
        int legacy = 0;
        List<int?> channels = [];
        var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { },
            audition: _ => { legacy++; return Task.CompletedTask; },
            manualRowAudition: (_, _, channel, _) =>
            {
                channels.Add(channel);
                return Task.CompletedTask;
            },
            isSchedulingAutomaticRows: () => scheduling);

        async Task Press(int row, int channel, PhysicalKey physical, Key logical, string text)
        {
            KeyEventArgs key = new() { Key = logical, PhysicalKey = physical };
            await editor.OnCellKeyDownAsync(row, channel, key);
            key.Handled.Should().BeTrue();
            TextInputEventArgs trailing = new() { Text = text };
            editor.OnCellTextInput(row, channel, trailing);
            trailing.Handled.Should().BeTrue();
        }

        // No presentation or compatible editor mapping is needed. Even
        // an event from the old cell must not relocate the edit cursor.
        await Press(0, 0, PhysicalKey.Digit4, Key.D4, "4");
        await Press(2, 1, PhysicalKey.Digit8, Key.D8, "8");
        editor.CursorForTesting.Row.Should().Be(0);
        editor.CursorForTesting.Channel.Should().Be(0);
        channels.Should().BeEmpty();
        legacy.Should().Be(0);

        scheduling = false;
        await Press(0, 0, PhysicalKey.Digit4, Key.D4, "4");
        await Press(1, 0, PhysicalKey.Digit8, Key.D8, "8");
        channels.Should().Equal(new int?[] { 0, null });
        editor.CursorForTesting.Row.Should().Be(2);
        legacy.Should().Be(0);

        // Re-enter automatic playback with the same editor and callbacks.
        scheduling = true;
        await Press(2, 0, PhysicalKey.Digit4, Key.D4, "4");
        editor.CursorForTesting.Row.Should().Be(2);
        channels.Should().HaveCount(2);
    }

    [AvaloniaTest]
    public async Task ContinuousFourAndEightCaptureRowsAndChannelsBeforeColdAcknowledgement()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Manual Test", rowCount: 8, channelCount: 2);
        var child = PatternDocumentEditor.CreateDataPattern(workspace, "Child", 8, 2);
        PatternDocumentEditor.SetNote(workspace, child, 3, 0, new StartPatternNote());
        PatternDocumentEditor.SetVolume(workspace, child, 3, 0, .5);
        TaskCompletionSource playback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(PatternEditorPlaybackCursor Cursor, long Timestamp, int? SelectedChannel)> requests = [];
        List<ManualPatternRowCapture> gestures = [];
        int legacy = 0;
        PatternEditorControl editor = new(
            new Window(), workspace, pattern, () => { }, _ => { },
            audition: _ => { legacy++; return Task.CompletedTask; },
            manualRowAudition: (cursor, timestamp, selectedChannel, _) =>
            {
                requests.Add((cursor, timestamp, selectedChannel));
                gestures.Add(workspace.Document.CaptureManualPatternRow(cursor.PatternId,
                    cursor.PatternRow, selectedChannel, cursor.SequenceId, cursor.SequenceEntryIndex));
                return playback.Task;
            });
        editor.SetInputSkipRowsForTesting(3);
        KeyEventArgs Eight() => new()
        { Key = Key.D8, PhysicalKey = PhysicalKey.Digit8, KeyModifiers = KeyModifiers.None };
        long before = Stopwatch.GetTimestamp();
        KeyEventArgs first = Eight(), second = new() { Key = Key.D4, PhysicalKey = PhysicalKey.Digit4 };
        Task one = editor.OnCellKeyDownAsync(0, 0, first);
        Task two = Task.CompletedTask;
        try
        {
            one.IsCompleted.Should().BeFalse();
            first.Handled.Should().BeTrue();
            editor.CursorForTesting.Row.Should().Be(1, "row audition advances one row regardless of note-entry skip");
            TextInputEventArgs trailing = new() { Text = "8" };
            editor.OnCellTextInput(0, 0, trailing);
            trailing.Handled.Should().BeTrue();
            editor.CursorForTesting.Row.Should().Be(1);
            PatternDocumentEditor.SetVolume(workspace, child, 3, 0, .25);
            two = editor.OnCellKeyDownAsync(1, 1, second);
            second.Handled.Should().BeTrue();
            two.IsCompleted.Should().BeFalse();
            editor.CursorForTesting.Row.Should().Be(2);
            requests.Should().HaveCount(2);
            requests[0].Cursor.Should().Be(new PatternEditorPlaybackCursor(pattern.Id, 0, null, null));
            requests[1].Cursor.Should().Be(new PatternEditorPlaybackCursor(pattern.Id, 1, null, null));
            requests[0].SelectedChannel.Should().BeNull();
            requests[1].SelectedChannel.Should().Be(1);
            PatternDocumentEditor.SetVolume(workspace, child, 3, 0, 0);
            gestures.Should().HaveCount(2);
            double? ChildVolume(ManualPatternRowCapture gesture)
                => gesture.Revision.Objects[child.Id].Value.CaptureRow(3)
                    .EnumerateRawSteps(new SequencingContext { ResolvePatternSourcesAtRowTime = true })
                    .OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands)
                    .OfType<StartNoteCommand>().Single().Volume;
            ChildVolume(gestures[0]).Should().Be(.5);
            ChildVolume(gestures[1]).Should().Be(.25);
            Assert.That(gestures[0].Revision.Metadata, Is.SameAs(gestures[1].Revision.Metadata));
            TextInputEventArgs fourTrailing = new() { Text = "4" };
            editor.OnCellTextInput(1, 1, fourTrailing);
            fourTrailing.Handled.Should().BeTrue();
            editor.CursorForTesting.Row.Should().Be(2);
            Assert.That(requests[0].Timestamp, Is.InRange(before, requests[1].Timestamp));
            Assert.That(requests[1].Timestamp, Is.LessThanOrEqualTo(Stopwatch.GetTimestamp()));
            legacy.Should().Be(0);
        }
        finally
        {
            playback.TrySetResult();
            await Task.WhenAll(one, two);
        }
        editor.CursorForTesting.Row.Should().Be(2, "late acknowledgements cannot move the cursor");
        var four = new KeyEventArgs { Key = Key.D4, PhysicalKey = PhysicalKey.Digit4 };
        await editor.OnCellKeyDownAsync(2, 0, four);
        four.Handled.Should().BeTrue();
        legacy.Should().Be(0, "both keys use the continuous path");
        requests.Should().HaveCount(3);
        requests[2].SelectedChannel.Should().Be(0);
        gestures[2].Revision.Objects[child.Id].Value.CaptureRow(3)
            .EnumerateRawSteps(new SequencingContext { ResolvePatternSourcesAtRowTime = true })
            .OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands)
            .OfType<StartNoteCommand>().Single().Volume.Should().Be(0);
        editor.CursorForTesting.Row.Should().Be(3);
    }

    [AvaloniaTest]
    public async Task NoteAndChordEntryDeliverEditedCellsOnceWithSkipAndOccurrenceIdentity()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Entry", 4, 4);
        var prefix = PatternDocumentEditor.CreateDataPattern(workspace, "Prefix", 1, 1);
        var sequence = new DataSequenceDefinition(workspace.Document.AllocateObjectId(), "Sequence");
        sequence.Entries.AddRange([new(prefix.Id), new(pattern.Id), new(pattern.Id)]);
        workspace.Document.Add(sequence);
        ObjectId sample = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new SampleDefinition(sample, "Source",
            new ExternalAssetReference(Path.GetFullPath("entry-not-loaded.wav"))));
        pattern.Grid.GetOrCreateCell(0, 0).Effects.Add(new RetriggerPatternEffect(0x22));
        pattern.Grid.GetOrCreateCell(0, 3).Note = new PatternNoteCut();
        pattern.Grid.GetOrCreateCell(2, 3).Note = new PatternNoteCut();
        pattern.Grid.GetOrCreateCell(2, 1).Effects.Add(new SetSpeedPatternEffect(3));
        var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 2);
        TaskCompletionSource playback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(PatternEditorPlaybackCursor Cursor, int? Channel, DataPatternDefinition.CapturedRow? Capture)> requests = [];
        List<ManualPatternRowCapture> gestures = [];
        var beforeEntry = workspace.Document.CaptureManualSongRevision();
        int legacy = 0;
        var editor = new PatternEditorControl(new Window(), workspace, context, () => { }, _ => { },
            liveAudition: new PatternLiveAuditionActions(_ => { legacy++; return Task.CompletedTask; }),
            manualRowAudition: (cursor, _, channel, capture) =>
            {
                requests.Add((cursor, channel, capture));
                gestures.Add(workspace.Document.CaptureManualPatternRow(cursor.PatternId,
                    cursor.PatternRow, channel, cursor.SequenceId, cursor.SequenceEntryIndex, capture));
                return playback.Task;
            });
        editor.SetInputSourceForTesting(sample);
        editor.SetInputSkipRowsForTesting(2);
        int initial = context.InitialDisplayRow;
        uint revision = workspace.Document.ManualPreparationRevision;
        KeyEventArgs first = new() { Key = Key.Z, PhysicalKey = PhysicalKey.Z };
        Task one = editor.OnCellKeyDownAsync(initial, 0, first);
        Task two = Task.CompletedTask;
        try
        {
            first.Handled.Should().BeTrue();
            editor.CursorForTesting.Row.Should().Be(initial + 2);
            one.IsCompleted.Should().BeFalse();
            editor.SelectInputChordForTesting(PatternChordType.Major);
            KeyEventArgs chord = new() { Key = Key.Z, PhysicalKey = PhysicalKey.Z };
            two = editor.OnCellKeyDownAsync(initial + 2, 0, chord);
            chord.Handled.Should().BeTrue();
            two.IsCompleted.Should().BeFalse();
            requests.Should().HaveCount(2);
            requests[0].Cursor.Should().Be(new PatternEditorPlaybackCursor(pattern.Id, 0, sequence.Id, 2));
            requests[1].Cursor.Should().Be(new PatternEditorPlaybackCursor(pattern.Id, 2, sequence.Id, 2));
            requests[0].Channel.Should().Be(0);
            requests[1].Channel.Should().BeNull();
            gestures.Should().HaveCount(2);
            Assert.That(gestures[0].Row, Is.SameAs(requests[0].Capture));
            Assert.That(gestures[1].Row, Is.SameAs(requests[1].Capture));
            Assert.That(gestures[0].SequenceEntryIndex, Is.EqualTo(2));
            Assert.That(gestures[1].SequenceEntryIndex, Is.EqualTo(2));
            int StartsAt(SongRevision<DataPatternDefinition.FrozenContent, ManualSongRevisionBase> view, int row)
                => view.Objects[pattern.Id].Value.CaptureRow(row)
                    .EnumerateRawSteps(new SequencingContext { ResolvePatternSourcesAtRowTime = true })
                    .OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands)
                    .OfType<StartNoteCommand>().Count();
            StartsAt(beforeEntry, 0).Should().Be(0);
            StartsAt(gestures[0].Revision, 0).Should().Be(1);
            StartsAt(gestures[0].Revision, 2).Should().Be(0);
            StartsAt(gestures[1].Revision, 0).Should().Be(1);
            StartsAt(gestures[1].Revision, 2).Should().Be(3);
            Assert.That(gestures[0].Revision.Metadata, Is.SameAs(gestures[1].Revision.Metadata));
            var firstCommands = requests[0].Capture!.EnumerateRawSteps(new SequencingContext())
                .OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands).ToArray();
            firstCommands.OfType<StartNoteCommand>().Should().ContainSingle();
            firstCommands.OfType<ApplyRetriggerCommand>().Should().ContainSingle();
            firstCommands.OfType<NoteCutCommand>().Should().BeEmpty();
            var chordEvents = requests[1].Capture!.EnumerateRawSteps(new SequencingContext())
                .OfType<RawPatternStep.Emit>().Select(e => e.Note).ToArray();
            chordEvents.Where(e => e.Commands.OfType<StartNoteCommand>().Any())
                .Select(e => e.Target).Should().Equal(ChannelTarget.Physical(0),
                    ChannelTarget.Physical(1), ChannelTarget.Physical(2));
            chordEvents.SelectMany(e => e.Commands).OfType<NoteCutCommand>().Should().BeEmpty();
            chordEvents.SelectMany(e => e.Commands).OfType<SetSpeedCommand>().Should().ContainSingle();
            legacy.Should().Be(0);
            workspace.Document.ManualPreparationRevision.Should().Be(revision);
        }
        finally
        {
            playback.TrySetResult();
            await Task.WhenAll(one, two);
        }
        requests.Should().HaveCount(2, "one delivery per gesture, including a chord");
        legacy.Should().Be(0);
    }

    [AvaloniaTest]
    public async Task FailedContinuousEightAdvancesExactlyOnce()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Failure", 3, 1);
        var editor = new PatternEditorControl(new Window(), workspace, pattern,
            () => { }, _ => { }, manualRowAudition: (_, _, _, _) =>
                Task.FromException(new InvalidOperationException("Preparation failed")));
        var key = new KeyEventArgs { Key = Key.D8, PhysicalKey = PhysicalKey.Digit8 };
        await editor.OnCellKeyDownAsync(0, 0, key);
        key.Handled.Should().BeTrue();
        editor.CursorForTesting.Row.Should().Be(1);
        editor._message.Text.Should().Contain("Preparation failed");
    }

    [AvaloniaTest]
    public async Task SkipThreeAndNoAudioHostStillAdvanceExactlyThreeRows()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Skip Test", rowCount: 8, channelCount: 1);
        PatternEditorControl editor = new(
            new Window(), workspace, pattern, () => { }, _ => { });
        editor.SetInputSkipRowsForTesting(3);

        KeyEventArgs keyDown = new()
        {
            Key = Key.Z,
            PhysicalKey = PhysicalKey.Z,
            KeyModifiers = KeyModifiers.None,
        };
        await editor.OnCellKeyDownAsync(0, 0, keyDown);
        keyDown.Handled.Should().BeTrue();
        editor.CursorForTesting.Row.Should().Be(3);
        editor.CursorForTesting.Field.Should().Be(PatternCellField.Note);

        TextInputEventArgs trailingText = new() { Text = "z" };
        editor.OnCellTextInput(0, 0, trailingText);
        trailingText.Handled.Should().BeTrue();
        editor.CursorForTesting.Row.Should().Be(3);
    }

}
