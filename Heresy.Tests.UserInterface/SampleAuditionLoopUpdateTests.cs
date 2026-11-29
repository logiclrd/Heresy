using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using AwesomeAssertions;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleAuditionLoopUpdateTests
{
    [AvaloniaTest]
    public void WaveformCommitRestartsLatchedNoteAtItsOriginalPitch()
    {
        var (dialog, sample, playback, events) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        events.Clear();

        SampleLoop updated = new(SampleLoopMode.Forward, 12, 40);
        Invoke(dialog, "CommitWaveformLoop", updated);
        sample.Loop.Should().Be(updated);
        events.Should().ContainSingle();
        events[0].Target.Should().Be(
            ChannelTarget.Virtual(PianoPreviewPlaybackController.SampleVoiceIdBase));
        events[0].Commands.Should().Equal(
            new NoteCutCommand(),
            new StartNoteCommand(sample.Id, PitchMultiplier: 1.0));

        Invoke(dialog, "CommitWaveformLoop",
            new SampleLoop(SampleLoopMode.Forward, 25, 45));
        events.Should().HaveCount(2,
            "latched preview voices remain eligible for loop-edit restarts");
        events[1].Target.Should().Be(events[0].Target);
    }

    [AvaloniaTest]
    public void FocusLossCommitRestartsAllLatchedVoicesWithoutApply()
    {
        var (dialog, sample, playback, events) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        double fifth = Math.Pow(2, 7.0 / 12);
        playback.HandleAsync(new PianoPreviewNoteOn(2, 7, fifth, true))
            .GetAwaiter().GetResult();
        Field<ComboBox>(dialog, "_loopMode").SelectedItem =
            SampleLoopMode.Forward;
        sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 64));
        events.Clear();
        Field<TextBox>(dialog, "_loopStart").Text = "7";
        Field<TextBox>(dialog, "_loopEnd").Text = "35";

        Invoke(dialog, "CommitLoopFields");

        sample.Loop.Should().Be(
            new SampleLoop(SampleLoopMode.Forward, 7, 35));
        events.Should().HaveCount(2);
        events[0].Target.Should().Be(
            ChannelTarget.Virtual(PianoPreviewPlaybackController.SampleVoiceIdBase));
        events[1].Target.Should().Be(
            ChannelTarget.Virtual(PianoPreviewPlaybackController.SampleVoiceIdBase + 1));
        events[0].Commands.Should().Equal(
            new NoteCutCommand(),
            new StartNoteCommand(sample.Id, PitchMultiplier: 1));
        events[1].Commands.Should().Equal(
            new NoteCutCommand(),
            new StartNoteCommand(sample.Id, PitchMultiplier: fifth));
    }

    [AvaloniaTest]
    public void NoLoopChangeDoesNotRetriggerLatchedPreview()
    {
        var (dialog, sample, playback, events) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        events.Clear();
        Invoke(dialog, "CommitWaveformLoop", sample.Loop);
        Invoke(dialog, "CommitLoopFields");
        events.Should().BeEmpty();
    }

    [AvaloniaTest]
    public void StoppedNotesAreNotRestartedBySubsequentLoopChanges()
    {
        var (dialog, sample, playback, events) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        playback.HandleAsync(new PianoPreviewStopAll())
            .GetAwaiter().GetResult();
        events.Clear();
        Invoke(dialog, "CommitWaveformLoop",
            new SampleLoop(SampleLoopMode.Forward, 10, 20));
        events.Should().BeEmpty();
    }

    [AvaloniaTest]
    public void LocalLoopUndoAndRedoRestartLatchedVoicesAndNoOpDoesNotRestart()
    {
        var (dialog, sample, playback, events) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        events.Clear();
        SampleLoop initial = sample.Loop;
        SampleLoop changed = new(SampleLoopMode.Forward, 12, 40);
        Invoke(dialog, "CommitWaveformLoop", changed);
        MenuItem undo = Field<MenuItem>(dialog, "_undo");
        MenuItem redo = Field<MenuItem>(dialog, "_redo");
        undo.IsEnabled.Should().BeTrue();
        redo.IsEnabled.Should().BeFalse();
        events.Clear();
        undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        sample.Loop.Should().Be(initial);
        events.Should().ContainSingle();
        events[0].Commands.Should().Equal(new NoteCutCommand(),
            new StartNoteCommand(sample.Id, PitchMultiplier: 1));
        undo.IsEnabled.Should().BeFalse();
        redo.IsEnabled.Should().BeTrue();
        events.Clear();
        redo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        sample.Loop.Should().Be(changed);
        events.Should().ContainSingle();
        events.Clear();
        Invoke(dialog, "ReplayHistory", true);
        events.Should().BeEmpty();
    }

    [AvaloniaTest]
    public void FocusLossCommitsSeparateFieldsAndRestoresExactPlacementNames()
    {
        DocumentWorkspace work = new();
        var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(),
            "Original", "test.wav", Wave());
        work.Document.Add(sample);
        SongTreeFolder root = work.Document.GetSectionRoot(SongTreeSection.Samples);
        SongTreeObject canonical = root.Children.OfType<SongTreeObject>().Single();
        SongTreeFolder folder = new("Other");
        root.Children.Add(folder);
        SongTreeObject alias = new("Alias", sample.Id);
        folder.Children.Add(alias);
        work.Document.MarkChanged(false);
        SampleEditorDialog dialog = new(work, sample);
        TextBox name = Field<TextBox>(dialog, "_name");
        TextBox start = Field<TextBox>(dialog, "_loopStart");
        TextBox end = Field<TextBox>(dialog, "_loopEnd");
        ComboBox mode = Field<ComboBox>(dialog, "_loopMode");
        MenuItem undo = Field<MenuItem>(dialog, "_undo");
        var originalAudio = SampleHistoryPayload.Capture(sample);
        name.Text = "Renamed";
        // Invalid active range must not change the mode or add history.
        start.Text = "10";
        end.Text = "1000";
        uint revision = work.Document.DocumentRevision;
        mode.SelectedItem = SampleLoopMode.Forward;
        sample.Name.Should().Be("Original");
        work.Document.DocumentRevision.Should().Be(revision);
        end.Text.Should().Be("0", "invalid input reverts to committed values");
        Invoke(dialog, "CommitNameField");
        // Set the range and mode in one selection commit for this fixture.
        start.Text = "10";
        end.Text = "40";
        mode.SelectedItem = SampleLoopMode.Forward;
        sample.Name.Should().Be("Renamed");
        canonical.Name.Should().Be("Renamed");
        alias.Name.Should().Be("Renamed");
        sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 10, 40));
        undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        sample.Name.Should().Be("Renamed", "loop and name are separate edits");
        sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 0, 0));
        undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        sample.Name.Should().Be("Original");
        canonical.Name.Should().Be("Original");
        alias.Name.Should().Be("Alias");
        sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 0, 0));
        sample.PendingAsset.Should().BeSameAs(originalAudio.Encoding);
        sample.PcmData.Should().BeSameAs(originalAudio.Pcm);
    }

    [AvaloniaTest]
    public void RelinkReplayUsesOwnedAudioAfterFilesDisappearAndCanSaveAgain()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-sample-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            DocumentWorkspace work = new();
            var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(),
                "Audio", "original.wav", Wave(8192));
            work.Document.Add(sample);
            string path = Path.Combine(directory, "song.hm");
            work.SaveAs(path);
            SampleEditorDialog dialog = new(work, sample);
            SampleHistoryPayload original = SampleHistoryPayload.Capture(sample);
            // A metadata-only Undo must not change persisted asset ownership.
            var asset = sample.Asset;
            Invoke(dialog, "CommitWaveformLoop", new SampleLoop(SampleLoopMode.Forward, 10, 30));
            Invoke(dialog, "ReplayHistory", false);
            sample.Asset.Should().BeSameAs(asset);
            sample.PendingAsset.Should().BeNull();

            string replacement = Path.Combine(directory, "replacement.wav");
            File.WriteAllBytes(replacement, Wave(-8192));
            Invoke(dialog, "CommitRelink", replacement);
            SampleHistoryPayload changed = SampleHistoryPayload.Capture(sample);
            changed.Encoding.Sha256.Should().NotBe(original.Encoding.Sha256);
            File.Delete(replacement);
            File.Delete(path);
            Invoke(dialog, "ReplayHistory", false);
            sample.PcmData.Should().BeSameAs(original.Pcm);
            sample.PendingAsset.Should().BeSameAs(original.Encoding);
            Invoke(dialog, "ReplayHistory", true);
            sample.PcmData.Should().BeSameAs(changed.Pcm);
            sample.PendingAsset.Should().BeSameAs(changed.Encoding);
            Invoke(dialog, "ReplayHistory", false);
            string restoredPath = Path.Combine(directory, "restored.hm");
            work.SaveAs(restoredPath);
            var restored = (SampleDefinition)SongDocumentStorage.Load(restoredPath).Objects[sample.Id];
            restored.PcmData!.GetSample(0, 0).Should().Be(0.25f);
            restored.Asset!.Sha256.Should().Be(original.Encoding.Sha256);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void RealModalWindowKeyboardAndMenuShareLocalHistory()
    {
        var (dialog, sample, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            Menu menu = ((DockPanel)dialog.Content!).Children.OfType<Menu>().Single();
            MenuItem[] top = menu.Items.OfType<MenuItem>().ToArray();
            top.Select(item => item.Header).Should().Equal("_File", "_Edit");
            top[0].Items.OfType<MenuItem>().Should().ContainSingle()
                .Which.Should().BeSameAs(Field<MenuItem>(dialog, "_closeMenuItem"));
            top[1].Items.OfType<MenuItem>().Should().Equal(
                Field<MenuItem>(dialog, "_undo"), Field<MenuItem>(dialog, "_redo"));
            Field<MenuItem>(dialog, "_undo").IsEnabled.Should().BeFalse();
            Field<MenuItem>(dialog, "_redo").IsEnabled.Should().BeFalse();
            Invoke(dialog, "CommitWaveformLoop", new SampleLoop(SampleLoopMode.Forward, 10, 30));
            TextBox name = Field<TextBox>(dialog, "_name");
            name.Focus().Should().BeTrue();
            dialog.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            sample.Loop.Mode.Should().Be(SampleLoopMode.None);
            Field<MenuItem>(dialog, "_redo").IsEnabled.Should().BeTrue();
            dialog.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            dialog.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            sample.Loop.Mode.Should().Be(SampleLoopMode.Forward);
            Field<MenuItem>(dialog, "_undo").IsEnabled.Should().BeTrue();
            name.Focus().Should().BeTrue();
            name.Text = "Renamed";
            name.CaretIndex = 2;
            name.SelectionStart = 1;
            name.SelectionEnd = 3;
            Field<MenuItem>(dialog, "_undo").IsEnabled.Should().BeTrue();
            dialog.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            name.Text.Should().Be("Test Sample");
            name.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(name);
            sample.Name.Should().Be("Test Sample");
            sample.Loop.Mode.Should().Be(SampleLoopMode.Forward);
            dialog.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            dialog.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            sample.Name.Should().Be("Renamed");
            AssertCaretAtEnd(name);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void RealFocusLossCommitsAndFocusedLoopUndoWorksWithoutApply()
    {
        var (dialog, sample, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var name = Field<TextBox>(dialog, "_name");
            var mode = Field<ComboBox>(dialog, "_loopMode");
            var start = Field<TextBox>(dialog, "_loopStart");
            var end = Field<TextBox>(dialog, "_loopEnd");
            name.Focus().Should().BeTrue();
            name.Text = "New name";
            start.Focus().Should().BeTrue();
            sample.Name.Should().Be("New name");
            mode.Focus().Should().BeTrue();
            mode.SelectedItem = SampleLoopMode.Forward;
            mode.IsFocused.Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 64),
                "mode selection commits before focus moves");
            start.Focus().Should().BeTrue();
            start.Text = "10";
            end.Focus().Should().BeTrue();
            sample.Loop.StartFrame.Should().Be(10);
            end.Text = "40";
            end.CaretIndex = 1;
            end.SelectionStart = 0;
            end.SelectionEnd = 1;
            dialog.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 10, 64));
            end.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(end);
            dialog.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            dialog.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 10, 40));
            end.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(end);
            end.Focus().Should().BeTrue();
            end.Text = "1000";
            name.Focus().Should().BeTrue();
            end.Text.Should().Be("40");
            sample.Loop.EndFrameExclusive.Should().Be(40);
            // Closing commits the last still-focused valid field.
            name.Text = "Final name";
            Field<MenuItem>(dialog, "_closeMenuItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            sample.Name.Should().Be("Final name");
            dialog.IsVisible.Should().BeFalse();
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
    }

    [AvaloniaTest]
    public void InvalidFocusedDraftUndoRestoresTextAndCaretWithoutConsumingAuthoredHistory()
    {
        var (dialog, sample, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = Field<TextBox>(dialog, "_loopStart");
            var name = Field<TextBox>(dialog, "_name");
            var work = Field<DocumentWorkspace>(dialog, "_workspace");
            Invoke(dialog, "CommitWaveformLoop", new SampleLoop(SampleLoopMode.Forward, 12, 40));
            start.Focus().Should().BeTrue();
            start.Text = "-1";
            start.CaretIndex = 1;
            start.SelectionStart = 0;
            start.SelectionEnd = 1;
            uint revision = work.Document.DocumentRevision;
            dialog.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            start.Text.Should().Be("12");
            start.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(start);
            work.Document.DocumentRevision.Should().Be(revision);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 12, 40));
            name.Focus().Should().BeTrue();
            name.Text = "";
            Invoke(dialog, "ReplayHistory", false);
            name.Text.Should().Be("Test Sample");
            AssertCaretAtEnd(name);
            work.Document.DocumentRevision.Should().Be(revision);
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 0, 0));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void TypedBoundaryPushesOppositeEndpointAndReplaysAsOneEdit()
    {
        var (dialog, sample, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = Field<TextBox>(dialog, "_loopStart");
            var end = Field<TextBox>(dialog, "_loopEnd");
            var name = Field<TextBox>(dialog, "_name");
            var work = Field<DocumentWorkspace>(dialog, "_workspace");
            Invoke(dialog, "CommitWaveformLoop", new SampleLoop(SampleLoopMode.Forward, 12, 40));
            uint revision = work.Document.AudioRevision;
            start.Focus().Should().BeTrue();
            start.Text = "50";
            end.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 50, 51));
            end.Text.Should().Be("51");
            work.Document.AudioRevision.Should().Be(revision + 1);
            end.Text = "20";
            name.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 19, 20));
            start.Text.Should().Be("19");
            work.Document.AudioRevision.Should().Be(revision + 2);
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 50, 51));
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 12, 40));
            Invoke(dialog, "ReplayHistory", true);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 50, 51));
            Invoke(dialog, "ReplayHistory", true);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 19, 20));

            // Equality also requires a one-frame active interval.
            start.Focus().Should().BeTrue();
            start.Text = "20";
            name.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 20, 21));
            // Impossible typed positions are rejected rather than pushed
            // outside the sample or below zero.
            start.Focus().Should().BeTrue();
            start.Text = "64";
            name.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 20, 21));
            end.Focus().Should().BeTrue();
            end.Text = "-1";
            name.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 20, 21));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void InactiveLoopBoundaryEditsRespectExclusiveEndWithoutChangingUntouchedDefault()
    {
        var (dialog, sample, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = Field<TextBox>(dialog, "_loopStart");
            var end = Field<TextBox>(dialog, "_loopEnd");
            var name = Field<TextBox>(dialog, "_name");
            var undo = Field<MenuItem>(dialog, "_undo");
            var redo = Field<MenuItem>(dialog, "_redo");
            var work = Field<DocumentWorkspace>(dialog, "_workspace");
            uint revision = work.Document.AudioRevision;
            SampleLoop initial = new(SampleLoopMode.None, 0, 0);
            start.Focus().Should().BeTrue();
            end.Focus().Should().BeTrue();
            name.Focus().Should().BeTrue();
            sample.Loop.Should().Be(initial);
            work.Document.AudioRevision.Should().Be(revision);
            undo.IsEnabled.Should().BeFalse();

            start.Focus().Should().BeTrue();
            start.Text = "22";
            end.Focus().Should().BeTrue();
            SampleLoop pushedEnd = new(SampleLoopMode.None, 22, 23);
            sample.Loop.Should().Be(pushedEnd);
            end.Text.Should().Be("23");
            work.Document.AudioRevision.Should().Be(revision + 1);

            end.Text = "10";
            name.Focus().Should().BeTrue();
            SampleLoop pushedStart = new(SampleLoopMode.None, 9, 10);
            sample.Loop.Should().Be(pushedStart);
            start.Text.Should().Be("9");
            work.Document.AudioRevision.Should().Be(revision + 2);

            // Equal endpoints are handled the same way as crossing.
            start.Focus().Should().BeTrue();
            start.Text = "10";
            end.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 10, 11));
            end.Text = "10";
            name.Focus().Should().BeTrue();
            sample.Loop.Should().Be(pushedStart);
            work.Document.AudioRevision.Should().Be(revision + 4);

            // The initial empty range remains a valid historical value.
            for (int i = 0; i < 4; i++) Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(initial);
            undo.IsEnabled.Should().BeFalse();
            start.Focus().Should().BeTrue();
            end.Focus().Should().BeTrue();
            sample.Loop.Should().Be(initial);
            redo.IsEnabled.Should().BeTrue();
            for (int i = 0; i < 4; i++) Invoke(dialog, "ReplayHistory", true);
            sample.Loop.Should().Be(pushedStart);
            redo.IsEnabled.Should().BeFalse();
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void ExplicitZeroEndClearsRangeAndModeInOneHistoryStep()
    {
        var (dialog, sample, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = Field<TextBox>(dialog, "_loopStart");
            var end = Field<TextBox>(dialog, "_loopEnd");
            var name = Field<TextBox>(dialog, "_name");
            var mode = Field<ComboBox>(dialog, "_loopMode");
            var work = Field<DocumentWorkspace>(dialog, "_workspace");
            SampleLoop empty = new(SampleLoopMode.None, 0, 0);

            foreach (SampleLoopMode originalMode in Enum.GetValues<SampleLoopMode>())
            {
                SampleLoop original = new(originalMode, 12, 40);
                Invoke(dialog, "CommitWaveformLoop", original);
                uint revision = work.Document.AudioRevision;
                end.Focus().Should().BeTrue();
                end.Text = "0";
                name.Focus().Should().BeTrue();
                sample.Loop.Should().Be(empty);
                start.Text.Should().Be("0");
                end.Text.Should().Be("0");
                mode.SelectedItem.Should().Be(SampleLoopMode.None);
                work.Document.AudioRevision.Should().Be(revision + 1);

                Invoke(dialog, "ReplayHistory", false);
                sample.Loop.Should().Be(original);
                mode.SelectedItem.Should().Be(originalMode);
                work.Document.AudioRevision.Should().Be(revision + 2);
                Invoke(dialog, "ReplayHistory", true);
                sample.Loop.Should().Be(empty);
                mode.SelectedItem.Should().Be(SampleLoopMode.None);
                work.Document.AudioRevision.Should().Be(revision + 3);
            }

            // A reset remains the same editable baseline as a new import.
            mode.SelectedItem = SampleLoopMode.Forward;
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 64));
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(empty);
            start.Focus().Should().BeTrue();
            start.Text = "22";
            end.Focus().Should().BeTrue();
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 22, 23));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void LoopModeSelectionCommitsImmediatelyAndReplayDoesNotCreateAnotherStep()
    {
        var (dialog, sample, playback, events) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var mode = Field<ComboBox>(dialog, "_loopMode");
            var undo = Field<MenuItem>(dialog, "_undo");
            var redo = Field<MenuItem>(dialog, "_redo");
            var work = Field<DocumentWorkspace>(dialog, "_workspace");
            playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
            events.Clear();
            uint revision = work.Document.AudioRevision;
            mode.Focus().Should().BeTrue();
            mode.SelectedItem = SampleLoopMode.Forward;
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 64));
            mode.IsFocused.Should().BeTrue();
            work.Document.AudioRevision.Should().Be(revision + 1);
            events.Should().ContainSingle();
            mode.SelectedItem = SampleLoopMode.PingPong;
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.PingPong, 0, 64));
            work.Document.AudioRevision.Should().Be(revision + 2);
            events.Should().HaveCount(2);
            undo.IsEnabled.Should().BeTrue();
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Mode.Should().Be(SampleLoopMode.Forward);
            mode.SelectedItem.Should().Be(SampleLoopMode.Forward);
            work.Document.AudioRevision.Should().Be(revision + 3);
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 0, 0));
            mode.SelectedItem.Should().Be(SampleLoopMode.None);
            undo.IsEnabled.Should().BeFalse();
            redo.IsEnabled.Should().BeTrue();
            Invoke(dialog, "ReplayHistory", true);
            Invoke(dialog, "ReplayHistory", true);
            sample.Loop.Mode.Should().Be(SampleLoopMode.PingPong);
            mode.SelectedItem.Should().Be(SampleLoopMode.PingPong);
            redo.IsEnabled.Should().BeFalse();
            work.Document.AudioRevision.Should().Be(revision + 6);
            events.Should().HaveCount(6);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void FileCloseUsesNormalWindowCloseAndDisposesOnlyLocalHistory()
    {
        var (dialog, sample, playback, events) = Setup();
        dialog.Show();
        try
        {
            Invoke(dialog, "CommitWaveformLoop", new SampleLoop(SampleLoopMode.Forward, 10, 30));
            var committed = sample.Loop;
            Field<MenuItem>(dialog, "_undo").IsEnabled.Should().BeTrue();
            playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
            events.Clear();
            int closing = 0, closed = 0;
            dialog.Closing += (_, _) => closing++;
            dialog.Closed += (_, _) => closed++;
            var close = Field<MenuItem>(dialog, "_closeMenuItem");
            close.Header.Should().Be("_Close");
            close.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            closing.Should().Be(1);
            closed.Should().Be(1);
            dialog.IsVisible.Should().BeFalse();
            sample.Loop.Should().Be(committed, "Close is not an undo or cancel of committed edits");
            playback.HasVoices.Should().BeFalse();
            Invoke(dialog, "ReplayHistory", false);
            sample.Loop.Should().Be(committed, "the closed dialog's local history cannot replay");
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
    }

    private static (SampleEditorDialog Dialog, SampleDefinition Sample,
        PianoPreviewPlaybackController Playback, List<LivePlaybackEvent> Events)
        Setup()
    {
        DocumentWorkspace workspace = new();
        ObjectId id = workspace.Document.AllocateObjectId();
        // A real authoring Sample has owned decoded and encoded audio.
        SampleDefinition sample = SampleDefinition.CreateImported(
            id, "Test Sample", "test.wav", Wave());
        workspace.Document.Add(sample);
        List<LivePlaybackEvent> events = [];
        SampleEditorDialog dialog = new(
            workspace, sample,
            new PatternLiveAuditionActions(ev =>
            {
                events.Add(ev);
                return Task.CompletedTask;
            }));
        return (dialog, sample,
            Field<PianoPreviewPlaybackController>(dialog, "_previewPlayback"),
            events);
    }

    private static byte[] Wave(short value = 0)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8); writer.Write(36 + 128);
            writer.Write("WAVEfmt "u8); writer.Write(16);
            writer.Write((short)1); writer.Write((short)1);
            writer.Write(8000); writer.Write(16000);
            writer.Write((short)2); writer.Write((short)16);
            writer.Write("data"u8); writer.Write(128);
            for (int i = 0; i < 64; i++) writer.Write(value);
        }
        return stream.ToArray();
    }

    private static void AssertCaretAtEnd(TextBox box)
    {
        int length = box.Text!.Length;
        box.CaretIndex.Should().Be(length);
        box.SelectionStart.Should().Be(length);
        box.SelectionEnd.Should().Be(length);
    }

    private static T Field<T>(SampleEditorDialog dialog, string name)
        => (T)typeof(SampleEditorDialog)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(dialog)!;

    private static void Invoke(SampleEditorDialog dialog,
        string method, params object[] arguments)
        => typeof(SampleEditorDialog)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(dialog, arguments);
}
