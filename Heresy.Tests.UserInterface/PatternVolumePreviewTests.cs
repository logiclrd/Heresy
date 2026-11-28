using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;

using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternVolumePreviewTests
{
    [TestCase("48", 5, "58")]
    [TestCase("03", 6, "63")]
    [TestCase("00", 0, "00")]
    [TestCase("..", 4, "40")]
    [TestCase("48", 6, "68")]
    [TestCase("48", 7, "78")]
    [TestCase("48", 8, "88")]
    [TestCase("48", 9, "98")]
    public void PendingTextUsesStoredUnitsOrZeroWithoutChangingValue(
        string committed, int tens, string expected)
    {
        Assert.That(PatternVolumePreviewRenderer.PendingText(tens, committed),
            Is.EqualTo(expected));
        Assert.That(() => PatternVolumePreviewRenderer.PendingText(10, committed),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [AvaloniaTest]
    public void LostCellFocusCommitsExactlyTheDisplayedPartialVolume()
    {
        foreach ((string initial, string firstDigit, string preview, int committed) in new[]
        {
            ("48", "5", "58", 58), ("03", "6", "63", 63),
            ("..", "4", "40", 40), ("00", "0", "00", 0),
            ("48", "6", "68", 64), ("03", "7", "73", 64),
            ("48", "8", "88", 64), ("..", "9", "90", 64),
            ("64", "9", "94", 64),
        })
        {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        if (initial != "..")
            PatternDocumentEditor.SetVolume(workspace, pattern, 0, 0,
                int.Parse(initial) / 64.0);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        TextBlock display = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
        Border cell = Fields<Border>(editor, "_cellBorders")[(0, 0)];
        uint before = workspace.Document.AudioRevision;

        Type(editor, 0, 0, firstDigit);
        Assert.That(string.Concat(((Run)display.Inlines![0]).Text,
            ((Run)display.Inlines[1]).Text),
            Is.EqualTo(preview));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before));

        cell.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));

        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(committed / 64.0));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(
            before + (initial == committed.ToString("00") ? 0U : 1U)));
        Assert.That(Cursor(editor).Row, Is.Zero,
            "focus-loss commit must not advance the tracker cursor");
        Assert.That(display.Text, Is.EqualTo(committed.ToString("00")));
        Assert.That(display.Inlines, Is.Empty);
        cell.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(
            before + (initial == committed.ToString("00") ? 0U : 1U)),
            "repeated focus loss cannot commit again");
        }
    }

    [AvaloniaTest]
    public void ClampedPartialVolumePreservesItsPreviewUntilFocusLoss()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        PatternDocumentEditor.SetVolume(workspace, pattern, 0, 0, 48.0 / 64.0);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        TextBlock display = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
        uint before = workspace.Document.AudioRevision;

        Type(editor, 0, 0, "6");
        Assert.That(((Run)display.Inlines![0]).Text, Is.EqualTo("6"));
        Assert.That(((Run)display.Inlines[1]).Text, Is.EqualTo("8"));
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(48.0 / 64.0));
        Fields<Border>(editor, "_cellBorders")[(0, 0)]
            .RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(1.0));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));
        Assert.That(display.Text, Is.EqualTo("64"));
        Assert.That(display.Inlines, Is.Empty);
    }

    [AvaloniaTest]
    public async Task BackspaceCancelsOnlyTheTentativeFirstDigit()
    {
        foreach ((string initial, string typed, string preview) in new[]
        {
            ("48", "7", "78"), ("..", "9", "90"),
            ("64", "6", "64"), ("03", "5", "53"),
        })
        {
            DocumentWorkspace workspace = new();
            DataPatternDefinition pattern =
                PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
            if (initial != "..")
                PatternDocumentEditor.SetVolume(workspace, pattern, 0, 0,
                    int.Parse(initial) / 64.0);
            PatternEditorControl editor = Editor(workspace, pattern);
            SetCursor(editor, 0, 0, PatternCellField.Volume);
            uint audioBefore = workspace.Document.AudioRevision;
            uint docBefore = workspace.Document.DocumentRevision;
            Type(editor, 0, 0, typed);
            TextBlock display = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
            Assert.That(string.Concat(((Run)display.Inlines![0]).Text,
                ((Run)display.Inlines[1]).Text), Is.EqualTo(preview));

            KeyEventArgs backspace = new() { Key = Key.Back };
            Task task = (Task)typeof(PatternEditorControl)
                .GetMethod("OnCellKeyDownAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(editor, [0, 0, backspace])!;
            await task;

            Assert.That(backspace.Handled, Is.True);
            Assert.That(Cursor(editor).Row, Is.Zero);
            Assert.That(Cursor(editor).Channel, Is.Zero);
            Assert.That(Cursor(editor).Field, Is.EqualTo(PatternCellField.Volume));
            Assert.That(display.Text, Is.EqualTo(initial));
            Assert.That(display.Inlines, Is.Empty);
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audioBefore));
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(docBefore));
            Assert.That(pattern.Grid[0, 0]?.Volume,
                Is.EqualTo(initial == ".." ? (double?)null
                    : int.Parse(initial) / 64.0));
            Fields<Border>(editor, "_cellBorders")[(0, 0)]
                .RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audioBefore),
                "cancelled first digit must not resurrect during focus loss");

            // A cancelled first digit cannot become the tens digit for
            // the next key. The new key starts an entirely fresh preview.
            Type(editor, 0, 0, "3");
            Assert.That(string.Concat(((Run)display.Inlines![0]).Text,
                ((Run)display.Inlines[1]).Text),
                Is.EqualTo(PatternVolumePreviewRenderer.PendingText(3, initial)));
            Assert.That(pattern.Grid[0, 0]?.Volume,
                Is.EqualTo(initial == ".." ? (double?)null
                    : int.Parse(initial) / 64.0));
        }
    }

    [AvaloniaTest]
    public void CompletedTwoDigitEntryClampsButStillAdvancesAndRenders64()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 4, 1);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        uint audioBefore = workspace.Document.AudioRevision;

        Type(editor, 0, 0, "6");
        TextBlock first = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
        Assert.That(string.Concat(((Run)first.Inlines![0]).Text,
            ((Run)first.Inlines[1]).Text), Is.EqualTo("60"));
        Type(editor, 0, 0, "9");
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(1.0));
        Assert.That(first.Text, Is.EqualTo("64"));
        Assert.That(Cursor(editor).Row, Is.EqualTo(1));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audioBefore + 1));

        Type(editor, 1, 0, "9");
        TextBlock second = Fields<TextBlock>(editor, "_volumeTexts")[(1, 0)];
        Assert.That(string.Concat(((Run)second.Inlines![0]).Text,
            ((Run)second.Inlines[1]).Text), Is.EqualTo("90"));
        Type(editor, 1, 0, "9");
        Assert.That(pattern.Grid[1, 0]!.Volume, Is.EqualTo(1.0));
        Assert.That(second.Text, Is.EqualTo("64"));
        Assert.That(Cursor(editor).Row, Is.EqualTo(2));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audioBefore + 2));
    }

    [AvaloniaTest]
    public async Task KeyboardNavigationCommitsPendingVolumeBeforeChangingCells()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        uint before = workspace.Document.AudioRevision;
        Type(editor, 0, 0, "4");

        KeyEventArgs key = new() { Key = Key.Down };
        Task task = (Task)typeof(PatternEditorControl)
            .GetMethod("OnCellKeyDownAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(editor, [0, 0, key])!;
        await task;
        Assert.That(Cursor(editor).Row, Is.EqualTo(1));
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(40.0 / 64.0));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));
        Assert.That(Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)].Text,
            Is.EqualTo("40"));
    }

    [AvaloniaTest]
    public void WindowDeactivationCommitsPartialVolumeBeforeReleasingPreview()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        Type(editor, 0, 0, "3");
        uint before = workspace.Document.AudioRevision;

        Invoke(editor, "OnOwnerDeactivated", null!, EventArgs.Empty);

        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(30.0 / 64.0));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));
        Assert.That(Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)].Text,
            Is.EqualTo("30"));
    }

    [AvaloniaTest]
    public void RemovingPatternEditorCommitsDisplayedPartialVolume()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        Window owner = new() { Width = 900, Height = 500 };
        PatternEditorControl editor = new(owner, workspace, pattern,
            () => { }, _ => { });
        owner.Content = editor;
        owner.Show();
        owner.UpdateLayout();
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        Type(editor, 0, 0, "2");
        uint before = workspace.Document.AudioRevision;

        owner.Content = new TextBlock { Text = "Different editor" };

        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(20.0 / 64.0));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));
        owner.Close();
    }

    [AvaloniaTest]
    public void HostSavePreflightMakesPendingVolumeDirtyAndPersistsIt()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        string path = Path.Combine(Path.GetTempPath(),
            $"heresy-partial-volume-{Guid.NewGuid():N}.hm.json");
        try
        {
            workspace.SaveAs(path);
            Assert.That(workspace.IsModified, Is.False);
            PatternEditorControl editor = Editor(workspace, pattern);
            SetCursor(editor, 0, 0, PatternCellField.Volume);
            Type(editor, 0, 0, "4");
            Assert.That(workspace.IsModified, Is.False,
                "the first digit remains an uncommitted presentation preview");

            editor.CommitPendingVolumeOnLeavingEditor();

            Assert.That(workspace.IsModified, Is.True,
                "save and replace guards must see the pending volume mutation");
            Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(40.0 / 64.0));
            workspace.Save();
            Assert.That(workspace.IsModified, Is.False);
            DocumentWorkspace reopened = new();
            reopened.Open(path);
            DataPatternDefinition restored =
                (DataPatternDefinition)reopened.Document.Objects[pattern.Id];
            Assert.That(restored.Grid[0, 0]!.Volume, Is.EqualTo(40.0 / 64.0));
            editor.CommitPendingVolumeOnLeavingEditor();
            Assert.That(workspace.IsModified, Is.False,
                "repeated host preflight is a no-op");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [AvaloniaTest]
    public void PendingRendererUsesFocusBrushAndNormalThemeForegroundForSecondDigit()
    {
        foreach (IBrush normal in new IBrush[] { Brushes.White, Brushes.Black })
        {
            TextBlock label = new() { Text = "48", Foreground = normal };
            IBrush focused = Brushes.DeepSkyBlue;
            PatternVolumePreviewRenderer.ShowPending(label, 5, "48", focused);
            Assert.That(label.Inlines, Has.Count.EqualTo(2));
            Run first = (Run)label.Inlines![0];
            Run second = (Run)label.Inlines[1];
            Assert.Multiple(() =>
            {
                Assert.That(first.Text, Is.EqualTo("5"));
                Assert.That(first.Foreground, Is.SameAs(focused));
                Assert.That(second.Text, Is.EqualTo("8"));
                Assert.That(second.Foreground, Is.SameAs(normal),
                    "unstyled units digit inherits the active theme foreground");
            });
            PatternVolumePreviewRenderer.Restore(label, "48");
            Assert.That(label.Text, Is.EqualTo("48"));
            Assert.That(label.Inlines, Is.Empty);
        }
    }

    [AvaloniaTest]
    public void TwoStepTypingOnlyPreviewsFirstDigitAndCommitsAndAdvancesAfterSecond()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        PatternDocumentEditor.SetVolume(workspace, pattern, 0, 0, 48.0 / 64.0);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        var volumes = Fields<TextBlock>(editor, "_volumeTexts");
        var fields = Fields<Border>(editor, "_volumeFields");
        TextBlock label = volumes[(0, 0)];
        uint revision = workspace.Document.AudioRevision;
        uint docRevision = workspace.Document.DocumentRevision;

        Type(editor, 0, 0, "5");
        Run first = (Run)label.Inlines![0];
        Run second = (Run)label.Inlines[1];
        Assert.That(first.Text, Is.EqualTo("5"));
        Assert.That(second.Text, Is.EqualTo("8"));
        Assert.That(first.Foreground, Is.SameAs(fields[(0, 0)].BorderBrush));
        Assert.That(fields[(0, 0)].BorderBrush, Is.SameAs(Brushes.Gray),
            "the detached editor has no actual keyboard focus");
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(48.0 / 64.0),
            "a tentative tens digit never writes to the document");
        Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(docRevision));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));

        Type(editor, 0, 0, "2");
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(52.0 / 64.0));
        Assert.That(label.Inlines, Is.Empty);
        Assert.That(label.Text, Is.EqualTo("52"));
        Assert.That(Cursor(editor).Row, Is.EqualTo(1));
        Assert.That(Cursor(editor).Field, Is.EqualTo(PatternCellField.Volume));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
    }

    [AvaloniaTest]
    public void CompletedOverRangeEntryClampsAndNextHighDigitPreviewsWithoutCommit()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        TextBlock first = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
        uint before = workspace.Document.AudioRevision;

        Type(editor, 0, 0, "6");
        Assert.That(((Run)first.Inlines![0]).Text, Is.EqualTo("6"));
        Assert.That(((Run)first.Inlines[1]).Text, Is.EqualTo("0"));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before));

        Type(editor, 0, 0, "5");
        Assert.That(first.Text, Is.EqualTo("64"));
        Assert.That(first.Inlines, Is.Empty);
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(1.0));
        Assert.That(Cursor(editor).Row, Is.EqualTo(1));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));

        Type(editor, 1, 0, "7");
        TextBlock second = Fields<TextBlock>(editor, "_volumeTexts")[(1, 0)];
        Assert.That(((Run)second.Inlines![0]).Text, Is.EqualTo("7"));
        Assert.That(((Run)second.Inlines[1]).Text, Is.EqualTo("0"));
        Assert.That(pattern.Grid[1, 0], Is.Null,
            "first digits including 7–9 remain only a preview");
        Assert.That(Cursor(editor).Row, Is.EqualTo(1));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));
    }

    [AvaloniaTest]
    public void NavigationAndEditModeChangesCancelPendingPreview()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 4, 2);
        PatternDocumentEditor.SetVolume(workspace, pattern, 0, 0, 0.5);
        PatternEditorControl editor = Editor(workspace, pattern);
        TextBlock label = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
        uint rev = workspace.Document.AudioRevision;

        SetCursor(editor, 0, 0, PatternCellField.Volume);
        Type(editor, 0, 0, "2");
        Assert.That(label.Inlines, Has.Count.EqualTo(2));
        SetCursor(editor, 1, 0, PatternCellField.Volume);
        Assert.That(label.Text, Is.EqualTo("32"));
        Assert.That(label.Inlines, Is.Empty);

        // The next digit on the new row starts a new pair, not the
        // second digit of the old cell's abandoned pair.
        Type(editor, 1, 0, "3");
        var next = Fields<TextBlock>(editor, "_volumeTexts")[(1, 0)];
        Assert.That(((Run)next.Inlines![0]).Text, Is.EqualTo("3"));
        Assert.That(pattern.Grid[1, 0], Is.Null);

        SetCursor(editor, 1, 1, PatternCellField.Note);
        Assert.That(next.Text, Is.EqualTo(".."));
        Assert.That(next.Inlines, Is.Empty);
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(rev));
    }

    [AvaloniaTest]
    public void RefreshGridRestoresCommittedContentAndCancelsFirstDigit()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 3, 1);
        PatternEditorControl editor = Editor(workspace, pattern);
        SetCursor(editor, 0, 0, PatternCellField.Volume);
        Type(editor, 0, 0, "4");
        Assert.That(Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)].Inlines,
            Has.Count.EqualTo(2));
        Invoke(editor, "RefreshGrid");
        TextBlock restored = Fields<TextBlock>(editor, "_volumeTexts")[(0, 0)];
        Assert.That(restored.Text, Is.EqualTo(".."));
        Assert.That(restored.Inlines, Is.Empty);
        Assert.That(pattern.Grid[0, 0], Is.Null);
    }

    private static PatternEditorControl Editor(
        DocumentWorkspace workspace, DataPatternDefinition pattern)
        => new(new Window(), workspace, pattern, () => { }, _ => { });

    private static void SetCursor(
        PatternEditorControl editor, int row, int channel, PatternCellField field)
    {
        Cursor(editor).SetPosition(row, channel, field);
        Invoke(editor, "RefreshCursorVisuals");
    }

    private static PatternEffectCursor Cursor(PatternEditorControl editor)
        => (PatternEffectCursor)typeof(PatternEditorControl)
            .GetField("_cursor", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(editor)!;

    private static Dictionary<(int Row, int Channel), T> Fields<T>(
        PatternEditorControl editor, string name) where T : Control
        => (Dictionary<(int Row, int Channel), T>)
            typeof(PatternEditorControl)
                .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(editor)!;

    private static void Type(PatternEditorControl editor, int row, int channel, string text)
        => Invoke(editor, "OnCellTextInput", row, channel,
            new TextInputEventArgs { Text = text });

    private static void Invoke(PatternEditorControl editor, string name,
        params object[] args)
        => typeof(PatternEditorControl).GetMethod(name,
            BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, args);
}
