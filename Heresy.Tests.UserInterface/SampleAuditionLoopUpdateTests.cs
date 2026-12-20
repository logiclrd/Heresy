using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using Heresy.UserInterface;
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
    public void SampleRegionIsOneUndoEntryAndDoesNotChangeLoopOrPcm()
    {
        var (dialog, sample, playback, events, work) = Setup();
        dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 10, 30));
        var loop = sample.Loop;
        var pcm = sample.PcmData;
        var audio = SampleHistoryPayload.Capture(sample);
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
        events.Clear();
        uint revision = work.Document.AudioRevision;
        var region = new SampleRegion(35, 60);
        dialog.CommitWaveformRegion(region);
        Assert.That(sample.Region, Is.EqualTo(region));
        Assert.That(sample.Loop, Is.EqualTo(loop));
        Assert.That(sample.PcmData, Is.SameAs(pcm));
        Assert.That(SampleHistoryPayload.Capture(sample).Encoding, Is.SameAs(audio.Encoding));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
        events.Should().ContainSingle();
        dialog.ReplayHistory(false);
        Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
        Assert.That(sample.Loop, Is.EqualTo(loop));
        dialog.ReplayHistory(true);
        Assert.That(sample.Region, Is.EqualTo(region));
        Assert.That(sample.PcmData, Is.SameAs(pcm));
        Assert.That(sample.Loop, Is.EqualTo(loop));
    }

    [AvaloniaTest]
    public void WaveformCommitUpdatesLatchedNoteWithoutNewStart()
    {
        var (dialog, sample, playback, events, _) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        Assert.That(events.Single().Commands.Single(), Is.TypeOf<StartSamplePreviewCommand>());
        events.Clear();

        SampleLoop updated = new(SampleLoopMode.Forward, 12, 40);
        dialog.CommitWaveformLoop(updated);
        sample.Loop.Should().Be(updated);
        events.Should().ContainSingle();
        events[0].Target.Should().Be(
            ChannelTarget.Virtual(PianoPreviewPlaybackController.SampleVoiceIdBase));
        Assert.That(events[0].Commands.Single(), Is.TypeOf<UpdateSamplePreviewCommand>());
        Assert.That(((UpdateSamplePreviewCommand)events[0].Commands.Single()).Sound.SourceId, Is.EqualTo(sample.Id));

        dialog.CommitWaveformLoop(
            new SampleLoop(SampleLoopMode.Forward, 25, 45));
        events.Should().HaveCount(2,
            "latched preview voices remain eligible for loop-edit transitions");
        events[1].Target.Should().Be(events[0].Target);
    }

    [AvaloniaTest]
    public void FocusLossCommitUpdatesAllLatchedVoicesWithoutApply()
    {
        var (dialog, sample, playback, events, _) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        double fifth = Math.Pow(2, 7.0 / 12);
        playback.HandleAsync(new PianoPreviewNoteOn(2, 7, fifth, true))
            .GetAwaiter().GetResult();
        dialog._loopMode.SelectedItem =
            SampleLoopMode.Forward;
        sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 64));
        events.Clear();
        dialog._loopStart.Text = "7";
        dialog._loopEnd.Text = "35";

        dialog.CommitLoopFields();

        sample.Loop.Should().Be(
            new SampleLoop(SampleLoopMode.Forward, 7, 35));
        events.Should().HaveCount(2);
        events[0].Target.Should().Be(
            ChannelTarget.Virtual(PianoPreviewPlaybackController.SampleVoiceIdBase));
        events[1].Target.Should().Be(
            ChannelTarget.Virtual(PianoPreviewPlaybackController.SampleVoiceIdBase + 1));
        Assert.That(events[0].Commands.Single(), Is.TypeOf<UpdateSamplePreviewCommand>());
        Assert.That(events[1].Commands.Single(), Is.TypeOf<UpdateSamplePreviewCommand>());
        Assert.That(((UpdateSamplePreviewCommand)events[0].Commands.Single()).Sound,
            Is.SameAs(((UpdateSamplePreviewCommand)events[1].Commands.Single()).Sound));
    }

    [AvaloniaTest]
    public void NoLoopChangeDoesNotRetriggerLatchedPreview()
    {
        var (dialog, sample, playback, events, _) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        events.Clear();
        dialog.CommitWaveformLoop(sample.Loop);
        dialog.CommitLoopFields();
        events.Should().BeEmpty();
    }

    [AvaloniaTest]
    public void StoppedNotesAreNotRestartedBySubsequentLoopChanges()
    {
        var (dialog, sample, playback, events, _) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        playback.HandleAsync(new PianoPreviewStopAll())
            .GetAwaiter().GetResult();
        events.Clear();
        dialog.CommitWaveformLoop(
            new SampleLoop(SampleLoopMode.Forward, 10, 20));
        events.Should().BeEmpty();
    }

    [AvaloniaTest]
    public void LocalLoopUndoAndRedoUpdateLatchedVoicesAndNoOpDoesNotUpdate()
    {
        var (dialog, sample, playback, events, _) = Setup();
        playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true))
            .GetAwaiter().GetResult();
        events.Clear();
        SampleLoop initial = sample.Loop;
        SampleLoop changed = new(SampleLoopMode.Forward, 12, 40);
        dialog.CommitWaveformLoop(changed);
        MenuItem undo = dialog._undo;
        MenuItem redo = dialog._redo;
        undo.IsEnabled.Should().BeTrue();
        redo.IsEnabled.Should().BeFalse();
        events.Clear();
        undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        sample.Loop.Should().Be(initial);
        events.Should().ContainSingle();
        Assert.That(events[0].Commands.Single(), Is.TypeOf<UpdateSamplePreviewCommand>());
        undo.IsEnabled.Should().BeFalse();
        redo.IsEnabled.Should().BeTrue();
        events.Clear();
        redo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        sample.Loop.Should().Be(changed);
        events.Should().ContainSingle();
        events.Clear();
        dialog.ReplayHistory(true);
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
        TextBox name = dialog._name;
        TextBox start = dialog._loopStart;
        TextBox end = dialog._loopEnd;
        ComboBox mode = dialog._loopMode;
        MenuItem undo = dialog._undo;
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
        dialog.CommitNameField();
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
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 10, 30));
            dialog.ReplayHistory(false);
            sample.Asset.Should().BeSameAs(asset);
            sample.PendingAsset.Should().BeNull();

            string replacement = Path.Combine(directory, "replacement.wav");
            File.WriteAllBytes(replacement, Wave(-8192));
            dialog.CommitRelink(replacement);
            SampleHistoryPayload changed = SampleHistoryPayload.Capture(sample);
            changed.Encoding.Sha256.Should().NotBe(original.Encoding.Sha256);
            File.Delete(replacement);
            File.Delete(path);
            dialog.ReplayHistory(false);
            sample.PcmData.Should().BeSameAs(original.Pcm);
            sample.PendingAsset.Should().BeSameAs(original.Encoding);
            dialog.ReplayHistory(true);
            sample.PcmData.Should().BeSameAs(changed.Pcm);
            sample.PendingAsset.Should().BeSameAs(changed.Encoding);
            dialog.ReplayHistory(false);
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
        var (dialog, sample, _, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            Menu menu = ((DockPanel)dialog.Content!).Children.OfType<Menu>().Single();
            MenuItem[] top = menu.Items.OfType<MenuItem>().ToArray();
            top.Select(item => item.Header).Should().Equal("_File", "_Edit");
            top[0].Items.OfType<MenuItem>().Should().ContainSingle()
                .Which.Should().BeSameAs(dialog._closeMenuItem);
            top[1].Items.OfType<MenuItem>().Should().Equal(
                dialog._undo, dialog._redo);
            dialog._undo.IsEnabled.Should().BeFalse();
            dialog._redo.IsEnabled.Should().BeFalse();
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 10, 30));
            TextBox name = dialog._name;
            name.Focus().Should().BeTrue();
            dialog.KeyPress(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            sample.Loop.Mode.Should().Be(SampleLoopMode.None);
            dialog._redo.IsEnabled.Should().BeTrue();
            dialog.KeyPress(Key.Y, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Y, "y");
            dialog.KeyRelease(Key.Y, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Y, "y");
            sample.Loop.Mode.Should().Be(SampleLoopMode.Forward);
            dialog._undo.IsEnabled.Should().BeTrue();
            name.Focus().Should().BeTrue();
            name.Text = "Renamed";
            name.CaretIndex = 2;
            name.SelectionStart = 1;
            name.SelectionEnd = 3;
            dialog._undo.IsEnabled.Should().BeTrue();
            dialog.KeyPress(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            name.Text.Should().Be("Test Sample");
            name.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(name);
            sample.Name.Should().Be("Test Sample");
            sample.Loop.Mode.Should().Be(SampleLoopMode.Forward);
            dialog.KeyPress(Key.Y, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Y, "y");
            dialog.KeyRelease(Key.Y, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Y, "y");
            sample.Name.Should().Be("Renamed");
            AssertCaretAtEnd(name);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void RealFocusLossCommitsAndFocusedLoopUndoWorksWithoutApply()
    {
        var (dialog, sample, _, _, _) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var name = dialog._name;
            var mode = dialog._loopMode;
            var start = dialog._loopStart;
            var end = dialog._loopEnd;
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
            dialog.KeyPress(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 10, 64));
            end.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(end);
            dialog.KeyPress(Key.Y, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Y, "y");
            dialog.KeyRelease(Key.Y, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Y, "y");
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
            dialog._closeMenuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            sample.Name.Should().Be("Final name");
            dialog.IsVisible.Should().BeFalse();
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
    }

    [AvaloniaTest]
    public void InvalidFocusedDraftUndoRestoresTextAndCaretWithoutConsumingAuthoredHistory()
    {
        var (dialog, sample, _, _, work) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = dialog._loopStart;
            var name = dialog._name;
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 12, 40));
            start.Focus().Should().BeTrue();
            start.Text = "-1";
            start.CaretIndex = 1;
            start.SelectionStart = 0;
            start.SelectionEnd = 1;
            uint revision = work.Document.DocumentRevision;
            dialog.KeyPress(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            dialog.KeyRelease(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            start.Text.Should().Be("12");
            start.IsFocused.Should().BeTrue();
            AssertCaretAtEnd(start);
            work.Document.DocumentRevision.Should().Be(revision);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 12, 40));
            name.Focus().Should().BeTrue();
            name.Text = "";
            dialog.ReplayHistory(false);
            name.Text.Should().Be("Test Sample");
            AssertCaretAtEnd(name);
            work.Document.DocumentRevision.Should().Be(revision);
            dialog.ReplayHistory(false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 0, 0));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void TypedBoundaryPushesOppositeEndpointAndReplaysAsOneEdit()
    {
        var (dialog, sample, _, _, work) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = dialog._loopStart;
            var end = dialog._loopEnd;
            var name = dialog._name;
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 12, 40));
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
            dialog.ReplayHistory(false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 50, 51));
            dialog.ReplayHistory(false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 12, 40));
            dialog.ReplayHistory(true);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 50, 51));
            dialog.ReplayHistory(true);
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
        var (dialog, sample, _, _, work) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = dialog._loopStart;
            var end = dialog._loopEnd;
            var name = dialog._name;
            var undo = dialog._undo;
            var redo = dialog._redo;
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
            for (int i = 0; i < 4; i++) dialog.ReplayHistory(false);
            sample.Loop.Should().Be(initial);
            undo.IsEnabled.Should().BeFalse();
            start.Focus().Should().BeTrue();
            end.Focus().Should().BeTrue();
            sample.Loop.Should().Be(initial);
            redo.IsEnabled.Should().BeTrue();
            for (int i = 0; i < 4; i++) dialog.ReplayHistory(true);
            sample.Loop.Should().Be(pushedStart);
            redo.IsEnabled.Should().BeFalse();
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTest]
    public void ExplicitZeroEndClearsRangeAndModeInOneHistoryStep()
    {
        var (dialog, sample, _, _, work) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var start = dialog._loopStart;
            var end = dialog._loopEnd;
            var name = dialog._name;
            var mode = dialog._loopMode;
            SampleLoop empty = new(SampleLoopMode.None, 0, 0);

            foreach (SampleLoopMode originalMode in Enum.GetValues<SampleLoopMode>())
            {
                SampleLoop original = new(originalMode, 12, 40);
                dialog.CommitWaveformLoop(original);
                uint revision = work.Document.AudioRevision;
                end.Focus().Should().BeTrue();
                end.Text = "0";
                name.Focus().Should().BeTrue();
                sample.Loop.Should().Be(empty);
                start.Text.Should().Be("0");
                end.Text.Should().Be("0");
                mode.SelectedItem.Should().Be(SampleLoopMode.None);
                work.Document.AudioRevision.Should().Be(revision + 1);

                dialog.ReplayHistory(false);
                sample.Loop.Should().Be(original);
                mode.SelectedItem.Should().Be(originalMode);
                work.Document.AudioRevision.Should().Be(revision + 2);
                dialog.ReplayHistory(true);
                sample.Loop.Should().Be(empty);
                mode.SelectedItem.Should().Be(SampleLoopMode.None);
                work.Document.AudioRevision.Should().Be(revision + 3);
            }

            // A reset remains the same editable baseline as a new import.
            mode.SelectedItem = SampleLoopMode.Forward;
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 64));
            dialog.ReplayHistory(false);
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
        var (dialog, sample, playback, events, work) = Setup();
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var mode = dialog._loopMode;
            var undo = dialog._undo;
            var redo = dialog._redo;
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
            dialog.ReplayHistory(false);
            sample.Loop.Mode.Should().Be(SampleLoopMode.Forward);
            mode.SelectedItem.Should().Be(SampleLoopMode.Forward);
            work.Document.AudioRevision.Should().Be(revision + 3);
            dialog.ReplayHistory(false);
            sample.Loop.Should().Be(new SampleLoop(SampleLoopMode.None, 0, 0));
            mode.SelectedItem.Should().Be(SampleLoopMode.None);
            undo.IsEnabled.Should().BeFalse();
            redo.IsEnabled.Should().BeTrue();
            dialog.ReplayHistory(true);
            dialog.ReplayHistory(true);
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
        var (dialog, sample, playback, events, _) = Setup();
        dialog.Show();
        try
        {
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 10, 30));
            var committed = sample.Loop;
            dialog._undo.IsEnabled.Should().BeTrue();
            playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
            events.Clear();
            int closing = 0, closed = 0;
            dialog.Closing += (_, _) => closing++;
            dialog.Closed += (_, _) => closed++;
            var close = dialog._closeMenuItem;
            close.Header.Should().Be("_Close");
            close.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            closing.Should().Be(1);
            closed.Should().Be(1);
            dialog.IsVisible.Should().BeFalse();
            sample.Loop.Should().Be(committed, "Close is not an undo or cancel of committed edits");
            playback.HasVoices.Should().BeFalse();
            dialog.ReplayHistory(false);
            sample.Loop.Should().Be(committed, "the closed dialog's local history cannot replay");
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
    }

    [AvaloniaTest]
    public void LocalMoveUndoRedoKeepsLiveInstancesAndLatchedPreview()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-local-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (dialog, sample, playback, events, work) = Setup();
            string path = Path.Combine(directory, "song.hm.json");
            work.SaveAs(path);
            var document = work.Document;
            var pcm = sample.PcmData;
            string original = sample.Asset!.FullPath;
            string moved = Path.Combine(path + ".pcm", "moved.wav");
            uint revision = document.AudioRevision;
            playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
            events.Clear();
            Assert.That(dialog.CommitMove(moved), Is.True);
            Assert.That(dialog.CommitMove(moved), Is.False);
            Assert.That(work.IsModified, Is.False);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(work.IsModified, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(dialog._redo.IsEnabled, Is.True);
            dialog.ReplayHistory(true);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
            Assert.That(work.IsModified, Is.False);
            Assert.That(work.Document, Is.SameAs(document));
            Assert.That(document.Objects[sample.Id], Is.SameAs(sample));
            Assert.That(sample.PcmData, Is.SameAs(pcm));
            Assert.That(document.AudioRevision, Is.EqualTo(revision));
            Assert.That(events, Is.Empty);
            Assert.That(playback.HasVoices, Is.True);
            Assert.That(((SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id]).Asset!.FullPath,
                Is.EqualTo(moved));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void MoveClearsMainWindowDirtyTitleBeforeModalEditorCloses()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-title-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var work = new DocumentWorkspace();
        MainWindow? window = null;
        SampleEditorDialog? dialog = null;
        try
        {
            string manifest = Path.Combine(directory, "song.hm.json");
            var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
            work.Document.Add(sample);
            work.SaveAs(manifest);
            var pending = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Other", "other.wav", Wave(123));
            work.Document.Add(pending);
            window = new MainWindow(work);
            window.Show();
            Assert.That(window.Title, Does.Contain(" *"));
            dialog = new SampleEditorDialog(work, sample);
            _ = dialog.ShowDialog(window);
            string original = sample.Asset!.FullPath;
            string moved = Path.Combine(manifest + ".pcm", "moved.wav");

            Assert.That(dialog.CommitMove(moved), Is.True);
            Assert.That(dialog.IsVisible, Is.True);
            Assert.That(work.IsModified, Is.False);
            Assert.That(window.Title, Does.Not.Contain(" *"));
            Assert.That(pending.PendingAsset, Is.Null);
            Assert.That(dialog._undo.IsEnabled, Is.True);

            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(window.Title, Does.Not.Contain(" *"));
            dialog.ReplayHistory(true);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
            Assert.That(window.Title, Does.Not.Contain(" *"));
            Assert.That(dialog.IsVisible, Is.True);
        }
        finally
        {
            dialog?.Close();
            work.New();
            window?.Close();
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public void LocalMoveFailurePreservesCursorAndRetrySucceeds()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-local-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (dialog, sample, _, _, work) = Setup();
            string path = Path.Combine(directory, "song.hm.json");
            work.SaveAs(path);
            string original = sample.Asset!.FullPath;
            string moved = Path.Combine(path + ".pcm", "moved.wav");
            Assert.That(dialog.CommitMove(moved), Is.True);
            byte[] manifest = File.ReadAllBytes(path);
            File.WriteAllBytes(original, [9]);
            uint revision = work.Document.DocumentRevision;
            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Assert.That(work.IsModified, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.True);
            Assert.That(dialog._redo.IsEnabled, Is.False);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(manifest));
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(new byte[] { 9 }));
            File.Delete(original);
            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(dialog._redo.IsEnabled, Is.True);
            Assert.That(work.IsModified, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void LocalPlacementReplaySavesOtherEditsAndPendingAssetsWithoutReplacingObjects()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-local-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            DocumentWorkspace work = new();
            var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
            var other = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Other", "other.wav", Wave(8192));
            work.Document.Add(sample);
            work.Document.Add(other);
            string path = Path.Combine(directory, "song.hm.json");
            work.SaveAs(path);
            other.ReplaceImportedEncoding("new-other.wav", Wave(-8192));
            other.Name = "Changed";
            work.Document.MarkChanged(true);
            var dialog = new SampleEditorDialog(work, sample);
            string original = sample.Asset!.FullPath;
            string moved = Path.Combine(path + ".pcm", "moved.wav");
            Assert.That(dialog.CommitMove(moved), Is.True);
            Assert.That(other.PendingAsset, Is.Null);
            dialog.ReplayHistory(false);
            Assert.That(work.Document.Objects[other.Id], Is.SameAs(other));
            Assert.That(other.Name, Is.EqualTo("Changed"));
            Assert.That(other.PendingAsset, Is.Null);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(work.IsModified, Is.False);
            var loaded = SongDocumentStorage.Load(path);
            Assert.That(loaded.Objects[other.Id].Name, Is.EqualTo("Changed"));
            Assert.That(((SampleDefinition)loaded.Objects[other.Id]).PcmData!.GetSample(0, 0), Is.EqualTo(-0.25f));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void LocalMoveOfPendingImportUndoAllocatesOrdinaryNameAndRedoRestoresExplicitLocation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-local-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            DocumentWorkspace work = new();
            string path = Path.Combine(directory, "song.hm.json");
            work.SaveAs(path);
            var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
            work.Document.Add(sample);
            var dialog = new SampleEditorDialog(work, sample);
            var pcm = sample.PcmData;
            string moved = Path.Combine(path + ".pcm", "moved.wav");
            Assert.That(dialog.CommitMove(moved), Is.True);
            string occupied = Path.Combine(path + ".pcm", "tone.wav");
            File.WriteAllBytes(occupied, [9]);
            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.Combine(path + ".pcm", "tone-2.wav")));
            Assert.That(sample.PendingAsset, Is.Null);
            Assert.That(sample.PcmData, Is.SameAs(pcm));
            Assert.That(File.ReadAllBytes(occupied), Is.EqualTo(new byte[] { 9 }));
            Assert.That(work.IsModified, Is.False);
            dialog.ReplayHistory(true);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
            Assert.That(work.IsModified, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void LocalOrdinaryUndoAfterMoveDoesNotSaveUntilCrossingMoveBoundary()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-local-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (dialog, sample, _, _, work) = Setup();
            string path = Path.Combine(directory, "song.hm.json");
            work.SaveAs(path);
            string original = sample.Asset!.FullPath;
            string moved = Path.Combine(path + ".pcm", "moved.wav");
            Assert.That(dialog.CommitMove(moved), Is.True);
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.Forward, 12, 40));
            work.Save();
            byte[] manifest = File.ReadAllBytes(path);
            dialog.ReplayHistory(false);
            Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.None, 0, 0)));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
            Assert.That(work.IsModified, Is.True);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(manifest));
            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(work.IsModified, Is.False);
            Assert.That(((SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id]).Loop,
                Is.EqualTo(sample.Loop));
            dialog.ReplayHistory(true);
            Assert.That(work.IsModified, Is.False);
            dialog.ReplayHistory(true);
            Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.Forward, 12, 40)));
            Assert.That(work.IsModified, Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void LocalPlacementReplayAfterPackingPreservesLiveAudioAndOldFiles()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-local-packed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (dialog, sample, playback, events, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            string moved = Path.Combine(manifest + ".pcm", "moved.wav");
            Assert.That(dialog.CommitMove(moved), Is.True);
            byte[] original = File.ReadAllBytes(manifest);
            byte[] bytes = File.ReadAllBytes(moved);
            string packed = Path.Combine(directory, "packed.hm");
            work.SaveAs(packed);
            var doc = work.Document;
            var pcm = sample.PcmData;
            uint revision = doc.AudioRevision;
            playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
            events.Clear();
            dialog.ReplayHistory(false);
            Assert.That(dialog._redo.IsEnabled, Is.True);
            Assert.That(work.IsModified, Is.False);
            dialog.ReplayHistory(true);
            Assert.That(dialog._redo.IsEnabled, Is.False);
            Assert.That(work.IsModified, Is.False);
            Assert.That(work.Document, Is.SameAs(doc));
            Assert.That(sample.PcmData, Is.SameAs(pcm));
            Assert.That(doc.AudioRevision, Is.EqualTo(revision));
            Assert.That(events, Is.Empty);
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(moved), Is.EqualTo(bytes));
            Assert.That(SongDocumentStorage.Load(packed).Objects.ContainsKey(sample.Id), Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task FailedMoveNamesTheOtherSampleInBothStorageForms()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-other-error-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (string kind in new[] { "packed", "unpacked" })
            {
                string root = Path.Combine(directory, kind);
                Directory.CreateDirectory(root);
                string source = Path.Combine(root, "tone.wav");
                string otherPath = Path.Combine(root, "drums.wav");
                string destination = Path.Combine(root, "moved.wav");
                File.WriteAllBytes(source, Wave());
                File.WriteAllBytes(otherPath, Wave());
                var work = new DocumentWorkspace();
                var sample = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Tone", source);
                var other = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "drums", otherPath);
                work.Document.Add(sample);
                work.Document.Add(other);
                string manifest = Path.Combine(root, kind == "packed" ? "song.hm" : "song.hm.json");
                work.SaveAs(manifest, JsonAssetPathMode.Relative);
                byte[] before = File.ReadAllBytes(manifest);
                byte[] original = File.ReadAllBytes(source);
                var dialog = new SampleEditorDialog(work, sample);
                File.Delete(otherPath);
                string? error = null;
                int reports = 0;
                Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(destination),
                    _ => throw new InvalidOperationException("New destination needs no confirmation."),
                    reportError: message =>
                    {
                        error = message;
                        reports++;
                        return Task.CompletedTask;
                    }), Is.False);
                Assert.That(reports, Is.EqualTo(1));
                Assert.That(error, Does.StartWith($"There is a problem with another sample.\n\nSample: drums (Object ID {other.Id})\nProblem: ")
                    .And.Contain(otherPath));
                Assert.That(dialog.MoveStatusForTesting, Is.EqualTo(error));
                Assert.That(sample.Asset!.FullPath, Is.EqualTo(source));
                Assert.That(other.Asset!.FullPath, Is.EqualTo(otherPath));
                Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
                Assert.That(File.ReadAllBytes(source), Is.EqualTo(original));
                Assert.That(dialog._undo.IsEnabled, Is.False);
                Assert.That(work.IsModified, Is.False);
                if (kind == "packed")
                    Assert.That(File.ReadAllBytes(destination), Is.EqualTo(original));
                else
                    Assert.That(File.Exists(destination), Is.False);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task MissingCurrentFileRecoveryDoesNotSaveOrRecordHistoryInEverySavedFormat()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-recover-current-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (string kind in new[] { "owned", "relative", "absolute", "packed" })
            {
                string root = Path.Combine(directory, kind);
                Directory.CreateDirectory(root);
                string source = Path.Combine(root, "tone.wav");
                File.WriteAllBytes(source, Wave());
                var work = new DocumentWorkspace();
                var sample = kind == "owned"
                    ? SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Tone", "tone.wav", Wave())
                    : SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Tone", source);
                work.Document.Add(sample);
                string manifest = Path.Combine(root, "song", kind == "packed" ? "song.hm" : "song.hm.json");
                work.SaveAs(manifest, kind == "absolute" ? JsonAssetPathMode.Absolute : JsonAssetPathMode.Relative);
                source = sample.Asset!.FullPath;
                byte[] before = File.ReadAllBytes(manifest);
                byte[] encoding = File.ReadAllBytes(source);
                var asset = sample.Asset;
                var pcm = sample.PcmData;
                var placement = sample.AuthoredPlacement;
                var pending = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Other", "other.wav", Wave());
                work.Document.Add(pending);
                var dialog = new SampleEditorDialog(work, sample);
                uint revision = work.Document.DocumentRevision;
                uint audioRevision = work.Document.AudioRevision;
                File.Delete(source);
                dialog.RefreshDiagnostics();
                Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));
                Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(source),
                    _ => throw new InvalidOperationException("Recovery must not request overwrite confirmation.")), Is.True);
                Assert.That(dialog.MoveStatusForTesting, Is.EqualTo("Missing Sample file restored from retained encoding."));
                Assert.That(File.ReadAllBytes(source), Is.EqualTo(encoding));
                Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
                Assert.That(sample.Asset, Is.SameAs(asset));
                Assert.That(sample.PcmData, Is.SameAs(pcm));
                Assert.That(sample.AuthoredPlacement, Is.EqualTo(placement));
                Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
                Assert.That(work.Document.AudioRevision, Is.EqualTo(audioRevision));
                Assert.That(work.IsModified, Is.True);
                Assert.That(pending.PendingAsset, Is.Not.Null);
                Assert.That(dialog._undo.IsEnabled, Is.False);
                Assert.That(dialog._redo.IsEnabled, Is.False);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task LinkedMoveInEverySavedFormatPreservesLinkAndLocalHistory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-linked-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (string kind in new[] { "relative", "absolute", "packed" })
            {
                string root = Path.Combine(directory, kind);
                Directory.CreateDirectory(root);
                string source = Path.Combine(root, "tone.wav");
                string destination = Path.Combine(root, "moved.wav");
                File.WriteAllBytes(source, Wave());
                var work = new DocumentWorkspace();
                var sample = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Tone", source);
                work.Document.Add(sample);
                Assert.That(new SampleEditorDialog(work, sample)._moveButton.IsVisible, Is.False);
                string manifest = Path.Combine(root, "song", kind == "packed" ? "song.hm" : "song.hm.json");
                work.SaveAs(manifest, kind == "absolute" ? JsonAssetPathMode.Absolute : JsonAssetPathMode.Relative);
                var dialog = new SampleEditorDialog(work, sample);
                Assert.That(dialog._moveButton.IsVisible, Is.True);
                Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));
                var pcm = sample.PcmData;
                Assert.That(await dialog.MoveWithPickerAsync((start, name) =>
                {
                    Assert.That(start, Is.EqualTo(root));
                    Assert.That(name, Is.EqualTo("tone.wav"));
                    return Task.FromResult<string?>(destination);
                }, _ => throw new InvalidOperationException("New destination needs no confirmation.")), Is.True);
                Assert.That(sample.Asset!.IsLinked, Is.True);
                Assert.That(sample.Asset.FullPath, Is.EqualTo(destination));
                Assert.That(dialog.MoveStatusForTesting, Is.EqualTo("A copy was made of the sample. Song saved."));
                Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));
                Assert.That(work.IsModified, Is.False);
                Assert.That(dialog._undo.IsEnabled, Is.True);
                dialog.ReplayHistory(false);
                Assert.That(sample.Asset!.FullPath, Is.EqualTo(source));
                Assert.That(sample.Asset.IsLinked, Is.True);
                Assert.That(work.IsModified, Is.False);
                Assert.That(dialog._redo.IsEnabled, Is.True);
                dialog.ReplayHistory(true);
                Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
                Assert.That(sample.Asset.IsLinked, Is.True);
                Assert.That(sample.PcmData, Is.SameAs(pcm));
                Assert.That(work.IsModified, Is.False);
                Assert.That(File.ReadAllBytes(source), Is.EqualTo(File.ReadAllBytes(destination)));
                Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset,
                    Is.EqualTo(sample.Asset));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task ExternalAssetPickersStartAtCurrentSourceDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-picker-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string library = Path.Combine(directory, "library");
            string nested = Path.Combine(library, "nested");
            Directory.CreateDirectory(nested);
            string source = Path.Combine(nested, "tone.wav");
            File.WriteAllBytes(source, Wave());
            var work = new DocumentWorkspace();
            string manifest = Path.Combine(directory, "song.hm.json");
            var sample = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Tone", source);
            work.Document.Add(sample);
            work.SaveAs(manifest, JsonAssetPathMode.Absolute);
            Directory.CreateDirectory(manifest + ".pcm");
            var dialog = new SampleEditorDialog(work, sample);
            Assert.That(dialog.GetAssetPickerStartDirectory(), Is.EqualTo(nested));
            Assert.That(await dialog.MoveWithPickerAsync((start, name) =>
            {
                Assert.That(start, Is.EqualTo(nested));
                Assert.That(name, Is.EqualTo("tone.wav"));
                return Task.FromResult<string?>(null);
            }, _ => throw new InvalidOperationException("No confirmation on cancel.")), Is.False);
            File.Delete(source);
            Assert.That(dialog.GetAssetPickerStartDirectory(), Is.EqualTo(nested));
            Directory.Delete(nested);
            Assert.That(dialog.GetAssetPickerStartDirectory(), Is.EqualTo(library));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(source));
            Assert.That(sample.Asset.IsLinked, Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task MovePickerCancelDoesNotCreateOwnedRootOrHistory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-picker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            DocumentWorkspace work = new();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
            work.Document.Add(sample);
            var dialog = new SampleEditorDialog(work, sample);
            byte[] before = File.ReadAllBytes(manifest);
            uint revision = work.Document.DocumentRevision;
            Assert.That(dialog._moveButton.IsVisible, Is.True);
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));
            Assert.That(await dialog.MoveWithPickerAsync((start, name) =>
            {
                Assert.That(start, Is.EqualTo(directory));
                Assert.That(name, Is.EqualTo("tone.wav"));
                return Task.FromResult<string?>(null);
            }, _ => throw new InvalidOperationException("No confirmation on cancel."),
                _ => throw new InvalidOperationException("No error dialog on cancel.")), Is.False);
            Assert.That(Directory.Exists(manifest + ".pcm"), Is.False);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Assert.That(sample.PendingAsset, Is.Not.Null);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task MovePickerVisibilityAndOwnedStartLocation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-picker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            Assert.That(new SampleEditorDialog(work, sample)._moveButton.IsVisible, Is.False);
            string packed = Path.Combine(directory, "song.hm");
            work.SaveAs(packed);
            Assert.That(new SampleEditorDialog(work, sample)._moveButton.IsVisible, Is.False);
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            Assert.That(dialog._moveButton.IsVisible, Is.True);
            string original = sample.Asset!.FullPath;
            string destination = Path.Combine(manifest + ".pcm", "moved.wav");
            Assert.That(await dialog.MoveWithPickerAsync((start, name) =>
            {
                Assert.That(start, Is.EqualTo(manifest + ".pcm"));
                Assert.That(name, Is.EqualTo(Path.GetFileName(original)));
                return Task.FromResult<string?>(destination);
            }, _ => throw new InvalidOperationException("New destination needs no confirmation.")), Is.True);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(work.IsModified, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public Task MoveIntoOwnedDirectoryAliasInformsBeforeCommitAndReturnMoveCopies()
        => QualifyOwnedDirectoryAliasAsync(junction: false);

    [AvaloniaTest]
    public Task MoveIntoOwnedJunctionInformsBeforeCommitAndReturnMoveCopies()
        => QualifyOwnedDirectoryAliasAsync(junction: true);

    private async Task QualifyOwnedDirectoryAliasAsync(bool junction)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("Native source retirement unavailable.");
        if (junction && !OperatingSystem.IsWindows()) Assert.Ignore("Windows junction fixture.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-alias-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string manifest = Path.Combine(directory, "song.hm.json");
        string alias = Path.Combine(manifest + ".pcm", "alias");
        try
        {
            var (_, sample, _, _, work) = Setup();
            work.SaveAs(manifest, JsonAssetPathMode.Relative);
            string original = sample.Asset!.FullPath;
            string shared = Path.Combine(directory, "shared");
            Directory.CreateDirectory(shared);
            CreateDirectoryAlias(alias, shared, junction);
            string destination = Path.Combine(alias, "moved.wav");
            var dialog = new SampleEditorDialog(work, sample);
            int notices = 0;
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));
            Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(destination),
                _ => throw new InvalidOperationException("New destination needs no confirmation."),
                informSharedDestination: message =>
                {
                    notices++;
                    Assert.That(message, Does.Contain(destination).And.Contain("shared"));
                    Assert.That(File.Exists(original), Is.True);
                    Assert.That(File.Exists(destination), Is.False);
                    return Task.CompletedTask;
                }), Is.True);
            Assert.That(notices, Is.EqualTo(1));
            Assert.That(File.Exists(original), Is.False);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(dialog.MoveStatusForTesting, Is.EqualTo("Sample moved and song saved."));
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));
            Assert.That(ToolTip.GetTip(dialog._moveButton), Is.EqualTo(
                "The path is inside the song's PCM directory, but subsequently passes through a symbolic link, junction or other special filesystem entry. As such, it is treated as potentially shared and not owned by the song, and a Move will perform a copy and leave the original file untouched."));
            Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(original),
                _ => throw new InvalidOperationException("New destination needs no confirmation."),
                informSharedDestination: _ => throw new InvalidOperationException("Ordinary destination needs no notice.")), Is.True);
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(File.ReadAllBytes(destination)));
            Assert.That(dialog.MoveStatusForTesting, Is.EqualTo("A copy was made of the sample. Song saved."));
        }
        finally
        {
            // Unlink the junction/symlink before recursive fixture cleanup.
            try { Directory.Delete(alias, recursive: false); }
            catch (DirectoryNotFoundException) { } // Creation may have failed or been skipped.
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void CreateDirectoryAlias(string alias, string target, bool junction)
    {
        if (junction)
        {
            // mklink is a cmd.exe built-in. The fixture paths are temporary
            // directories, not user-selected paths.
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", $"/d /c mklink /J \"{alias}\" \"{target}\"")
                { UseShellExecute = false, CreateNoWindow = true })
                ?? throw new InvalidOperationException("Cannot start junction fixture command.");
            process.WaitForExit();
            Assert.That(process.ExitCode, Is.Zero, "mklink /J failed.");
            return;
        }
        try { Directory.CreateSymbolicLink(alias, target); }
        catch (Exception ex) when (OperatingSystem.IsWindows()
            && (ex is UnauthorizedAccessException
                || (ex is IOException && (ex.HResult & 0xffff) == 1314)))
        {
            Assert.Ignore("Windows symbolic-link privilege unavailable: " + ex.Message);
        }
    }

    [AvaloniaTest]
    public async Task OrdinaryMoveReportsCopyWhenNewSiblingReferenceAppearsDuringPicker()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("Native source retirement unavailable.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-outcome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            string original = sample.Asset!.FullPath;
            string destination = Path.Combine(manifest + ".pcm", "moved.wav");
            var dialog = new SampleEditorDialog(work, sample);
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));

            Assert.That(await dialog.MoveWithPickerAsync((_, _) =>
            {
                var sibling = new SongDocument();
                sibling.Add(SampleDefinition.CreateLinked(sibling.AllocateObjectId(), "Shared", original));
                SongDocumentStorage.Save(Path.Combine(directory, "sibling.hm"), sibling);
                return Task.FromResult<string?>(destination);
            }, _ => throw new InvalidOperationException("New destination needs no confirmation.")), Is.True);
            Assert.That(File.Exists(original), Is.True);
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(File.ReadAllBytes(original)));
            Assert.That(dialog.MoveStatusForTesting, Is.EqualTo("A copy was made of the sample. Song saved."));
            Assert.That(work.IsModified, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task CopyCaptionExplainsMatchingMissingReferencesButIgnoresUnparseableSiblings()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("Native source retirement unavailable.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-copy-reason-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest, JsonAssetPathMode.Relative);
            var dialog = new SampleEditorDialog(work, sample);
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));

            string siblingPath = Path.Combine(directory, "sibling.hm");
            string otherPath = Path.Combine(directory, "unrelated.wav");
            string original = sample.Asset!.FullPath;
            string matchingPath = Path.Combine(directory, Path.GetFileName(original));
            File.WriteAllBytes(otherPath, Wave());
            File.WriteAllBytes(matchingPath, Wave());
            var sibling = new SongDocument();
            sibling.Add(SampleDefinition.CreateLinked(sibling.AllocateObjectId(), "Unrelated", otherPath));
            var matching = SampleDefinition.CreateLinked(sibling.AllocateObjectId(), "Matching", matchingPath);
            sibling.Add(matching);
            SongDocumentStorage.Save(siblingPath, sibling);
            File.Delete(otherPath);
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));

            File.Delete(matchingPath);
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));
            Assert.That(ToolTip.GetTip(dialog._moveButton), Is.TypeOf<string>());
            Assert.That((string)ToolTip.GetTip(dialog._moveButton)!,
                Does.Contain(siblingPath).And.Contain(matchingPath).And.Contain("Missing"));

            // Save a sibling containing only an unrelated reference while
            // its file exists; remove that file again before the Move.
            sibling.Remove(matching.Id);
            File.WriteAllBytes(otherPath, Wave());
            SongDocumentStorage.Save(siblingPath, sibling);
            File.Delete(otherPath);
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));
            string destination = Path.Combine(manifest + ".pcm", "moved.wav");
            Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(destination),
                _ => throw new InvalidOperationException("New destination needs no confirmation.")), Is.True);
            Assert.That(File.Exists(original), Is.False);
            Assert.That(File.Exists(destination), Is.True);
            Assert.That(dialog.MoveStatusForTesting, Is.EqualTo("Sample moved and song saved."));

            File.WriteAllText(siblingPath, "not a package");
            string brokenJson = Path.Combine(directory, "broken.hm.json");
            File.WriteAllText(brokenJson, "not JSON");
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));

            File.WriteAllText(brokenJson, "{}");
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));
            Assert.That((string)ToolTip.GetTip(dialog._moveButton)!, Does.Contain(brokenJson));

            File.Delete(brokenJson);
            File.Delete(siblingPath);
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task CopyCaptionCannotAuthorizeRetirementIfSiblingDisappearsDuringPicker()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("Native source retirement unavailable.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-copy-caption-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            string original = sample.Asset!.FullPath;
            string destination = Path.Combine(manifest + ".pcm", "moved.wav");
            var dialog = new SampleEditorDialog(work, sample);
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));

            string siblingPath = Path.Combine(directory, "sibling.hm");
            var sibling = new SongDocument();
            sibling.Add(SampleDefinition.CreateLinked(sibling.AllocateObjectId(), "Shared", original));
            SongDocumentStorage.Save(siblingPath, sibling);
            dialog.RefreshDiagnostics();
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move (make copy)..."));

            Assert.That(await dialog.MoveWithPickerAsync((_, _) =>
            {
                File.Delete(siblingPath);
                Assert.That(work.CanRetireMoveSource(sample), Is.True);
                return Task.FromResult<string?>(destination);
            }, _ => throw new InvalidOperationException("New destination needs no confirmation.")), Is.True);
            Assert.That(File.Exists(original), Is.True);
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(File.ReadAllBytes(original)));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task MovePickerRefusesStaleWorkspaceAfterAwait()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-picker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string destination = Path.Combine(manifest + ".pcm", "moved.wav");
            string other = Path.Combine(directory, "other.hm.json");
            Assert.That(await dialog.MoveWithPickerAsync((_, _) =>
            {
                work.SaveAs(other);
                return Task.FromResult<string?>(destination);
            }, _ => throw new InvalidOperationException("Stale selection must not be confirmed.")), Is.False);
            Assert.That(File.Exists(destination), Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(work.FilePath, Is.EqualTo(other));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task MovePickerExistingExactBytesRequiresConfirmationAndNeverOverwrites()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-picker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string original = sample.Asset!.FullPath;
            string destination = Path.Combine(manifest + ".pcm", "existing.wav");
            File.Copy(original, destination);
            byte[] before = File.ReadAllBytes(manifest);
            int confirmations = 0;
            Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(destination),
                _ => { confirmations++; return Task.FromResult(false); }), Is.False);
            Assert.That(confirmations, Is.EqualTo(1));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(await dialog.MoveWithPickerAsync((_, _) => Task.FromResult<string?>(destination),
                _ => { confirmations++; return Task.FromResult(true); }), Is.True);
            Assert.That(confirmations, Is.EqualTo(2));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(work.IsModified, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task NativeAuthorizedOverwritePreservesAudioAndHistory()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-authorized-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string original = sample.Asset!.FullPath;
            byte[] bytes = File.ReadAllBytes(original);
            string destination = Path.Combine(manifest + ".pcm", "existing.wav");
            File.WriteAllBytes(destination, Wave(123));
            var pcm = sample.PcmData;
            uint revision = work.Document.AudioRevision;
            Assert.That(await dialog.MoveWithNativeAuthorizationAsync((_, _) => Task.FromResult<string?>(destination)), Is.True);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            Assert.That(work.IsModified, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.True);
            dialog.ReplayHistory(false);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(bytes));
            dialog.ReplayHistory(true);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            Assert.That(sample.PcmData, Is.SameAs(pcm));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Assert.That(work.IsModified, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task NativeAuthorizedExactReuseDoesNotNeedAnotherPrompt()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-authorized-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string destination = Path.Combine(manifest + ".pcm", "existing.wav");
            File.Copy(sample.Asset!.FullPath, destination);
            Assert.That(await dialog.MoveWithNativeAuthorizationAsync((_, _) => Task.FromResult<string?>(destination)), Is.True);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(work.IsModified, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }


    [Test]
    public void CombinedManifestWarningListsEachPathOnceAndExplainsBothConsequences()
    {
        SampleManifestInspectionFailure[] failures =
        [
            new("first.hm", "Access denied"),
            new("second.hm.json", "File is in use"),
        ];
        string message = SampleEditorDialog.FormatUninspectableManifestWarning(failures, failures);
        Assert.That(message, Is.EqualTo(
            "Before removing the original filename and overwriting the destination, Heresy needs to check other songs, but these files could not be inspected:\n\n"
            + "first.hm: Access denied\nsecond.hm.json: File is in use"
            + "\n\nIf other songs reference the original filename, those references will become broken."
            + "\n\nOther songs referencing the destination may no longer load their Samples correctly."
            + "\n\nProceed anyway?"));
    }

    [Test]
    public void ManifestWarningRetainsDistinctScopesAndDiagnostics()
    {
        SampleManifestInspectionFailure[] retirement =
        [
            new("shared.hm", "Access denied"),
            new("source.hm", "File is in use"),
        ];
        SampleManifestInspectionFailure[] overwrite =
        [
            new("shared.hm", "File is in use"),
            new("target.hm", "Access denied"),
        ];
        string message = SampleEditorDialog.FormatUninspectableManifestWarning(retirement, overwrite);
        Assert.That(message, Does.Contain("shared.hm: Access denied; File is in use\n")
            .And.Contain("source.hm (original filename): File is in use\n")
            .And.Contain("target.hm (destination): Access denied"));
        Assert.That(message.Split("shared.hm", StringSplitOptions.None), Has.Length.EqualTo(2));
        Assert.That(SampleEditorDialog.FormatUninspectableManifestWarning(retirement, Array.Empty<SampleManifestInspectionFailure>()),
            Does.Contain("Before removing the original filename,").And.Not.Contain("overwriting the destination"));
        Assert.That(SampleEditorDialog.FormatUninspectableManifestWarning(Array.Empty<SampleManifestInspectionFailure>(), overwrite),
            Does.Contain("Before overwriting the destination,").And.Not.Contain("original filename"));
    }

    [AvaloniaTest]
    public async Task UninspectableManifestConfirmationCanCancelOrAuthorizeMove()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native source retirement unavailable.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-uncertainty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest, JsonAssetPathMode.Relative);
            string original = sample.Asset!.FullPath;
            string sibling = Path.Combine(directory, "unknown.hm.json");
            File.WriteAllText(sibling, "{}");
            var dialog = new SampleEditorDialog(work, sample);
            Assert.That(dialog._moveButton.Content, Is.EqualTo("_Move..."));
            string destination = Path.Combine(manifest + ".pcm", "moved.wav");
            byte[] before = File.ReadAllBytes(manifest);
            int prompts = 0;
            Task<bool> Confirm(string message, bool yes)
            {
                prompts++;
                Assert.That(message, Does.Contain(sibling).And.Contain("original filename").And.Contain("broken"));
                Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
                Assert.That(File.Exists(original), Is.True);
                Assert.That(File.Exists(destination), Is.False);
                return Task.FromResult(yes);
            }
            Assert.That(await dialog.MoveWithNativeAuthorizationAsync((_, _) => Task.FromResult<string?>(destination),
                confirmUninspectable: message => Confirm(message, false)), Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
            Assert.That(await dialog.MoveWithNativeAuthorizationAsync((_, _) => Task.FromResult<string?>(destination),
                confirmUninspectable: message => Confirm(message, true)), Is.True);
            Assert.That(prompts, Is.EqualTo(2));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(File.Exists(original), Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task WindowsMovePolicySuppressesSameFilePromptAndDoesNotSave()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-authorized-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string original = sample.Asset!.FullPath;
            byte[] before = File.ReadAllBytes(manifest);
            var pending = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Other", "other.wav", Wave());
            work.Document.Add(pending);
            Assert.That(await dialog.MoveWithPreparedPickerAsync((_, _, prepare) =>
            {
                var session = new NativeSaveDialogSession(path => SampleEditorDialog.WindowsMoveDecision(prepare(path, true)));
                Assert.That(session.OnOverwrite(original), Is.EqualTo(NativeSaveOverwriteResponse.Accept));
                session.OnFileOk(original);
                return Task.FromResult((PreparedSampleMove?)session.Complete(original).Decision.Token);
            }), Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(work.IsModified, Is.True);
            Assert.That(pending.PendingAsset, Is.Not.Null);
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task WindowsMovePolicyRequiresPromptAndRetainsPreconfirmationIdentity()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-authorized-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string original = sample.Asset!.FullPath;
            string destination = Path.Combine(manifest + ".pcm", "existing.wav");
            File.WriteAllBytes(destination, Wave(123));
            byte[] before = File.ReadAllBytes(manifest);
            Assert.That(await dialog.MoveWithPreparedPickerAsync((_, _, prepare) =>
            {
                var session = new NativeSaveDialogSession(path => SampleEditorDialog.WindowsMoveDecision(prepare(path, true)));
                Assert.That(session.OnOverwrite(destination), Is.EqualTo(NativeSaveOverwriteResponse.Default));
                File.Move(destination, destination + ".old");
                File.WriteAllBytes(destination, Wave(123));
                session.OnFileOk(destination);
                return Task.FromResult((PreparedSampleMove?)session.Complete(destination).Decision.Token);
            }), Is.False);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(Wave(123)));
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
            Assert.That(dialog._undo.IsEnabled, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task NativeAuthorizedMoveRefusesProtectedDestination()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-authorized-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            var other = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Other", "other.wav", Wave(123));
            work.Document.Add(other);
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string original = sample.Asset!.FullPath;
            string destination = other.Asset!.FullPath;
            byte[] before = File.ReadAllBytes(manifest);
            var errors = new List<string>();
            Assert.That(await dialog.MoveWithNativeAuthorizationAsync((_, _) => Task.FromResult<string?>(destination),
                message =>
                {
                    Assert.That(dialog._moveButton.IsEnabled, Is.False);
                    errors.Add(message);
                    return Task.CompletedTask;
                }), Is.False);
            Assert.That(errors, Has.Count.EqualTo(1));
            Assert.That(errors[0], Does.Contain("Cannot overwrite").And.Contain("Other").And.Contain("current song"));
            Assert.That(dialog._moveButton.IsEnabled, Is.True);
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(Wave(123)));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
            Assert.That(dialog._undo.IsEnabled, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public async Task WindowsMovePolicyCanRejectAndRetryWithinOnePicker()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Native identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-move-authorized-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (_, sample, _, _, work) = Setup();
            var other = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Other", "other.wav", Wave(123));
            work.Document.Add(other);
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest);
            var dialog = new SampleEditorDialog(work, sample);
            string destination = Path.Combine(manifest + ".pcm", "existing.wav");
            File.WriteAllBytes(destination, Wave(456));
            Assert.That(await dialog.MoveWithPreparedPickerAsync((_, _, prepare) =>
            {
                var session = new NativeSaveDialogSession(path => SampleEditorDialog.WindowsMoveDecision(prepare(path, true)));
                Assert.Throws<IOException>(() => session.OnOverwrite(other.Asset!.FullPath));
                Assert.That(session.OnOverwrite(destination), Is.EqualTo(NativeSaveOverwriteResponse.Default));
                session.OnFileOk(destination);
                return Task.FromResult((PreparedSampleMove?)session.Complete(destination).Decision.Token);
            }), Is.True);
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
            Assert.That(File.ReadAllBytes(other.Asset!.FullPath), Is.EqualTo(Wave(123)));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(Wave()));
            Assert.That(work.IsModified, Is.False);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void TrimImplicitlySavesAndEstablishesBothHistoryBaselines()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-trim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var (dialog, sample, playback, events, work) = Setup();
            string path = Path.Combine(directory, "song.hm");
            work.SaveAs(path);
            Assert.That(dialog._trimButton.IsEnabled, Is.False);
            work.RecordSongCheckpoint();
            dialog.CommitWaveformRegion(new SampleRegion(10, 50));
            dialog.CommitWaveformLoop(new SampleLoop(SampleLoopMode.PingPong, 5, 40));
            Assert.That(dialog._trimButton.IsEnabled, Is.True);
            Assert.That(dialog._undo.IsEnabled, Is.True);
            Assert.That(work.CanUndoSong, Is.True);
            var before = SampleHistoryPayload.Capture(sample);
            uint revision = work.Document.AudioRevision;
            playback.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true)).GetAwaiter().GetResult();
            events.Clear();
            Assert.That(dialog.CommitTrim(), Is.True);
            Assert.That(work.FilePath, Is.EqualTo(path));
            Assert.That(work.IsModified, Is.False);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
            Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.PingPong, 0, 30)));
            Assert.That(sample.PcmData!.HasSameAudio(before.Pcm.Slice(10,50)), Is.True);
            Assert.That(sample.Asset, Is.Not.Null);
            Assert.That(sample.PendingAsset, Is.Null);
            Assert.That(dialog._trimButton.IsEnabled, Is.False);
            Assert.That(events.Single().Commands.OfType<StartNoteCommand>().Single().SourceId, Is.EqualTo(sample.Id));
            Assert.That(dialog.CommitTrim(), Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(dialog._redo.IsEnabled, Is.False);
            Assert.That(work.CanUndoSong, Is.False);
            Assert.That(work.CanRedoSong, Is.False);
            Assert.That(work.TryUndoSong(), Is.False);
            dialog.ReplayHistory(false);
            Assert.That(sample.PcmData.FrameCount, Is.EqualTo(40));
            dialog.CommitWaveformRegion(new SampleRegion(1, 30));
            Assert.That(dialog._undo.IsEnabled, Is.True);
            dialog.ReplayHistory(false);
            Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(sample.PcmData.FrameCount, Is.EqualTo(40));
            var restored = (SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id];
            Assert.That(restored.PcmData!.HasSameAudio(sample.PcmData), Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void TrimPendingSampleInUntitledSongDoesNotSave()
        => TrimPendingSampleWithoutSaving(savedSong: false);

    [AvaloniaTest]
    public void TrimPendingSampleInSavedSongDoesNotSave()
        => TrimPendingSampleWithoutSaving(savedSong: true);

    private static void TrimPendingSampleWithoutSaving(bool savedSong)
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-trim-pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var work = new DocumentWorkspace();
            string path = Path.Combine(directory, "song.hm.json");
            string? existingPath = null;
            byte[]? existingBytes = null;
            byte[]? manifestBytes = null;
            if (savedSong)
            {
                var existing = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Existing", "existing.wav", Wave(123));
                work.Document.Add(existing);
                work.SaveAs(path, JsonAssetPathMode.Relative);
                existingPath = existing.Asset!.FullPath;
                existingBytes = File.ReadAllBytes(existingPath);
                manifestBytes = File.ReadAllBytes(path);
            }
            var sample = SampleDefinition.CreateImported(work.Document.AllocateObjectId(), "Pending", "pending.wav", Wave(42));
            work.Document.Add(sample);
            work.RecordSongCheckpoint();
            SongTreeEditor.RenameObject(work.Document, sample.Id, "Renamed");
            work.RecordSongCheckpoint();
            Assert.That(work.TryUndoSong(), Is.True);
            sample = (SampleDefinition)work.Document.Objects[sample.Id];
            Assert.That(work.CanUndoSong, Is.True);
            Assert.That(work.CanRedoSong, Is.True);
            Assert.That(sample.Asset, Is.Null);

            var dialog = new SampleEditorDialog(work, sample);
            dialog.CommitWaveformRegion(new SampleRegion(10, 50));
            dialog.CommitWaveformRegion(new SampleRegion(11, 49));
            dialog.ReplayHistory(false);
            Assert.That(dialog._undo.IsEnabled, Is.True);
            Assert.That(dialog._redo.IsEnabled, Is.True);
            Assert.That(sample.Region, Is.EqualTo(new SampleRegion(10, 50)));
            var before = SampleHistoryPayload.Capture(sample);
            uint revision = work.Document.AudioRevision;
            int savedEvents = 0;
            work.SavedBaselineEstablished += (_, _) => savedEvents++;
            var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories).OrderBy(f => f).ToArray();

            Assert.That(dialog.CommitTrim(out var result), Is.True);
            Assert.That(result.SongSaved, Is.False);
            Assert.That(result.RetainedOriginalPath, Is.Null);
            Assert.That(work.FilePath, Is.EqualTo(savedSong ? path : null));
            Assert.That(work.JsonPathMode, Is.EqualTo(savedSong ? (JsonAssetPathMode?)JsonAssetPathMode.Relative : null));
            Assert.That(work.IsModified, Is.True);
            Assert.That(savedEvents, Is.Zero);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(sample.PcmData!.HasSameAudio(before.Pcm.Slice(10, 50)), Is.True);
            Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
            Assert.That(sample.Asset, Is.Null);
            Assert.That(sample.PendingAsset, Is.Not.Null);
            Assert.That(sample.PendingAsset, Is.Not.SameAs(before.Encoding));
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(dialog._redo.IsEnabled, Is.False);
            Assert.That(work.CanUndoSong, Is.False);
            Assert.That(work.CanRedoSong, Is.False);
            Assert.That(work.RecordSongCheckpoint(), Is.False);
            Assert.That(Directory.GetFiles(directory, "*", SearchOption.AllDirectories).OrderBy(f => f).ToArray(), Is.EqualTo(files));
            if (savedSong)
            {
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(manifestBytes));
                Assert.That(File.ReadAllBytes(existingPath!), Is.EqualTo(existingBytes));
            }

            dialog.CommitWaveformRegion(new SampleRegion(1, 30));
            dialog.ReplayHistory(false);
            Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
            Assert.That(dialog._undo.IsEnabled, Is.False);
            Assert.That(sample.PcmData.FrameCount, Is.EqualTo(40));

            if (savedSong) work.Save();
            else work.SaveAs(path, JsonAssetPathMode.Relative);
            Assert.That(savedEvents, Is.EqualTo(1));
            Assert.That(work.IsModified, Is.False);
            Assert.That(sample.PendingAsset, Is.Null);
            var restored = (SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id];
            Assert.That(restored.PcmData!.HasSameAudio(sample.PcmData), Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void TrimLinkedSampleCreatesOwnedAssetAndRetainsOriginalAndDuplicate()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-trim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string original = Path.Combine(directory, "source.wav");
            byte[] bytes = Wave(123);
            File.WriteAllBytes(original, bytes);
            var work = new DocumentWorkspace();
            var sample = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Linked", original);
            sample.Region = new SampleRegion(8, 40);
            work.Document.Add(sample);
            var duplicate = SampleDefinition.CreateLinkedDuplicate(work.Document.AllocateObjectId(), sample);
            work.Document.Add(duplicate);
            string manifest = Path.Combine(directory, "song.hm.json");
            work.SaveAs(manifest, JsonAssetPathMode.Absolute);
            var dialog = new SampleEditorDialog(work, sample);
            var old = SampleHistoryPayload.Capture(sample);
            Assert.That(dialog.CommitTrim(out var result), Is.True);
            Assert.That(result.RetainedOriginalPath, Is.EqualTo(original));
            Assert.That(result.Linked, Is.True);
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(bytes));
            Assert.That(duplicate.PcmData, Is.SameAs(old.Pcm));
            Assert.That(duplicate.Asset!.IsLinked, Is.True);
            Assert.That(sample.Asset!.IsLinked, Is.False);
            Assert.That(sample.Asset.FullPath, Is.Not.EqualTo(original));
            Assert.That(work.IsModified, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            var restored = (SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id];
            Assert.That(restored.PcmData!.HasSameAudio(sample.PcmData), Is.True);
            Assert.That(restored.Region, Is.EqualTo(default(SampleRegion)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void TrimUntitledLinkedSampleSavesAsPartOfReplacement()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-trim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "source.wav");
            byte[] bytes = Wave(123);
            File.WriteAllBytes(source, bytes);
            var work = new DocumentWorkspace();
            var sample = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Linked", source);
            work.Document.Add(sample);
            work.RecordSongCheckpoint();
            var dialog = new SampleEditorDialog(work, sample);
            dialog.CommitWaveformRegion(new SampleRegion(5, 40));
            string path = Path.Combine(directory, "song.hm");
            Assert.That(dialog.CommitTrim(out var result, path), Is.True);
            Assert.That(result.SongSaved, Is.True);
            Assert.That(result.RetainedOriginalPath, Is.EqualTo(source));
            Assert.That(work.FilePath, Is.EqualTo(path));
            Assert.That(work.IsModified, Is.False);
            Assert.That(sample.PendingAsset, Is.Null);
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
            Assert.That(work.CanUndoSong, Is.False);
            Assert.That(dialog._undo.IsEnabled, Is.False);
            var restored = (SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id];
            Assert.That(restored.PcmData!.HasSameAudio(sample.PcmData), Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaTest]
    public void TrimSaveFailurePreservesOriginalAndBothHistories()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-trim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "source.wav");
            byte[] bytes = Wave(123);
            File.WriteAllBytes(source, bytes);
            var work = new DocumentWorkspace();
            var sample = SampleDefinition.CreateLinked(work.Document.AllocateObjectId(), "Linked", source);
            work.Document.Add(sample);
            work.RecordSongCheckpoint();
            var dialog = new SampleEditorDialog(work, sample);
            dialog.CommitWaveformRegion(new SampleRegion(5, 40));
            var before = SampleHistoryPayload.Capture(sample);
            uint revision = work.Document.DocumentRevision;
            string invalid = Path.Combine(directory, "not-a-song.txt");
            Assert.That(dialog.CommitTrim(out var result, out var failure, invalid), Is.False);
            Assert.That(result.Committed, Is.False);
            Assert.That(failure, Is.Not.Null, "the UI must receive the failure for its acknowledgement dialog");
            Assert.That(failure!.Message, Is.Not.Empty);
            Assert.That(work.FilePath, Is.Null);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Assert.That(sample.PcmData, Is.SameAs(before.Pcm));
            Assert.That(sample.PendingAsset, Is.Null);
            Assert.That(sample.Asset, Is.EqualTo(before.ObservedAsset));
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
            Assert.That(sample.Region, Is.EqualTo(new SampleRegion(5,40)));
            Assert.That(dialog._undo.IsEnabled, Is.True);
            Assert.That(work.CanUndoSong, Is.True);
            Assert.That(File.Exists(invalid), Is.False);
            dialog.ReplayHistory(false);
            Assert.That(dialog._redo.IsEnabled, Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static (SampleEditorDialog Dialog, SampleDefinition Sample,
        PianoPreviewPlaybackController Playback, List<LivePlaybackEvent> Events,
        DocumentWorkspace Workspace)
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
            dialog._previewPlayback,
            events, workspace);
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

}
