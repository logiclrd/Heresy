using System;
using System.Linq;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Scripting.Compilation;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGenerationTracePresentationTests
{
    private static PatternGenerationTracePresentation Model(string source)
    {
        var compiled = ScriptCompiler.CompilePatternGenerationTrace(
            new ScriptPatternDefinition((ObjectId)1U, "Projection")
            { Source = source, RowCount = 16, ChannelCount = 3 });
        Assert.That(compiled.Success, Is.True, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        return new(compiled.Program!.Capture());
    }

    private static long[] EventIds(PatternGenerationTracePresentation model)
        => model.Rows.Where(r => r.OccurrenceId.HasValue).Select(r => r.OccurrenceId!.Value).ToArray();

    [TestCase(1.0, "C4")]
    [TestCase(0.5, "C3")]
    [TestCase(2.0, "C5")]
    [TestCase(1.4983070768766815, "G4")]
    [TestCase(0.396240625180289, "G#2⁻ (×0.39624)")]
    [TestCase(2.7479072949161782, "~F5 (×2.7479)")]
    [TestCase(0.25, "C2")]
    public void PitchUsesChromaticNamesAndCompactMicrotonalRatios(double multiplier, string expected)
        => Assert.That(PatternGenerationTracePresentation.FormatPitch(multiplier), Is.EqualTo(expected));

    [Test]
    public void PitchToleranceIsMeasuredInCentsAndDoesNotAlterCapturedCommand()
    {
        double within = Math.Pow(2, 0.09 / 1200);
        double outside = Math.Pow(2, 0.11 / 1200);
        Assert.That(PatternGenerationTracePresentation.FormatPitch(within), Is.EqualTo("C4"));
        Assert.That(PatternGenerationTracePresentation.FormatPitch(outside), Does.StartWith("C4⁺ (×"));
        var model = Model("Note(0, 0, _O(17), 0.396240625180289);");
        foreach (var order in Enum.GetValues<PatternTraceOrder>())
        {
            model.SetOrder(order);
            Assert.That(model.Rows.Single(r => r.OccurrenceId.HasValue).Text,
                Does.Contain("pitch G#2⁻ (×0.39624)"));
        }
        var command = (StartNoteCommand)model.Trace.Events.Single().Note.Commands.Single();
        Assert.That(command.PitchMultiplier, Is.EqualTo(0.396240625180289));
    }

    [TestCase(-5.01, "~C4 (×")]
    [TestCase(-5, "C4⁻ (×")]
    [TestCase(-0.101, "C4⁻ (×")]
    [TestCase(-0.1, "C4")]
    [TestCase(0.1, "C4")]
    [TestCase(0.101, "C4⁺ (×")]
    [TestCase(5, "C4⁺ (×")]
    [TestCase(5.01, "~C4 (×")]
    public void TraceUsesSharedPitchThresholdsAndRetainsDetunedRatio(double cents, string expected)
    {
        double multiplier = Math.Pow(2, cents / 1200);
        string text = PatternGenerationTracePresentation.FormatPitch(multiplier);
        if (Math.Abs(cents) <= 0.1)
            Assert.That(text, Is.EqualTo(expected));
        else
        {
            Assert.That(text, Does.StartWith(expected).And.EndWith(")"));
            double displayed = double.Parse(text[(text.IndexOf('×') + 1)..^1],
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.That(Math.Abs(Math.Log2(displayed) - Math.Log2(multiplier)) * 1200,
                Is.LessThanOrEqualTo(0.1), "direction marks must not replace trace ratio precision");
        }
    }

    [TestCase(0.0000396240625180289)]
    [TestCase(0.00396240625180289)]
    [TestCase(123456.789)]
    [TestCase(double.MaxValue * 0.99)]
    [TestCase(3 * double.Epsilon)]
    public void MicrotonalRatioRoundingStaysWithinATenthOfACent(double multiplier)
    {
        string text = PatternGenerationTracePresentation.FormatPitch(multiplier);
        Assert.That(text, Does.Contain(" (×").And.EndWith(")"));
        int start = text.IndexOf('×') + 1;
        double displayed = double.Parse(text[start..^1], System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(double.IsFinite(displayed) && displayed > 0, Is.True);
        Assert.That(Math.Abs(Math.Log2(displayed) - Math.Log2(multiplier)) * 1200,
            Is.LessThanOrEqualTo(0.1));
    }

    [Test]
    public void ThreeOrdersRetainSameEventsStableTiesAndChannelHeaders()
    {
        var model = Model("""
            #order relaxed
            Note(4, 2, _O(17));
            Note(1, 0, _O(18));
            Tempo(1, 125);
            Cut(4, 0);
            Off(1, 2, timeOffsetSeconds: 0.25);
            """);
        Assert.That(model.Order, Is.EqualTo(PatternTraceOrder.OriginalOrder));
        Assert.That(EventIds(model), Is.EqualTo(new long[] { 0, 1, 2, 3, 4 }));
        var originalRows = model.Rows;
        model.SelectOccurrences(new long[] { 4, 0 }, primary: 4);
        var spans = model.SelectedSourceSpans.ToArray();
        model.SetOrder(PatternTraceOrder.PlaybackOrder);
        Assert.That(EventIds(model), Is.EqualTo(new long[] { 1, 2, 4, 0, 3 }));
        Assert.That(model.PrimaryRowIndex, Is.EqualTo(2));
        model.SetOrder(PatternTraceOrder.PlaybackOrderByChannel);
        Assert.That(EventIds(model), Is.EqualTo(new long[] { 2, 1, 3, 4, 0 }));
        Assert.That(model.Rows.Where(r => r.Kind == PatternTraceRowKind.ChannelHeader).Select(r => r.Text),
            Is.EqualTo(new[] { "Global controls", "Channel 0", "Channel 2" }));
        Assert.That(model.SelectedOccurrenceIds, Is.EqualTo(new long[] { 0, 4 }));
        Assert.That(model.PrimaryOccurrenceId, Is.EqualTo(4));
        Assert.That(model.Rows[model.PrimaryRowIndex].OccurrenceId, Is.EqualTo(4));
        Assert.That(model.SelectedSourceSpans, Is.EqualTo(spans));
        model.SetOrder(PatternTraceOrder.OriginalOrder);
        Assert.That(model.Rows, Is.SameAs(originalRows));
    }

    [Test]
    public void DroppedStrictEventsAndPartialFailuresRemainVisibleInEveryOrder()
    {
        var model = Model("Note(4, 0, _O(17)); Off(1, 0); Cut(17, 0);");
        Assert.That(model.Trace.Status, Is.EqualTo(PatternGenerationTraceStatus.Failed));
        foreach (var order in Enum.GetValues<PatternTraceOrder>())
        {
            model.SetOrder(order);
            Assert.That(EventIds(model), Is.EquivalentTo(new long[] { 0, 1 }));
            var dropped = model.Rows.Single(r => r.OccurrenceId == 1);
            Assert.That(dropped.Dropped, Is.True);
            Assert.That(dropped.Text, Does.Contain("Dropped in strict mode"));
            var status = model.Rows.Last();
            Assert.That(status.Kind, Is.EqualTo(PatternTraceRowKind.Status));
            Assert.That(status.Text, Does.StartWith("Generation failed — ").And.Contain(model.Trace.Detail!));
            Assert.That(status.Text, Does.Not.Contain("no audio published").And.Not.Contain("retained prefix only"));
            Assert.That(status.SourceSpan, Is.EqualTo(model.Trace.FailureContext!.SourceSpan));
        }
    }

    [TestCase(PatternGenerationTraceStatus.Failed, "Generation failed")]
    [TestCase(PatternGenerationTraceStatus.Canceled, "Generation canceled")]
    [TestCase(PatternGenerationTraceStatus.Truncated, "Generation truncated")]
    public void AbnormalStatusUsesConciseHeadingAndRetainsDetail(PatternGenerationTraceStatus status, string heading)
    {
        var completed = Model("Note(0, 0, _O(17));");
        var model = new PatternGenerationTracePresentation(completed.Trace with
        {
            Status = status,
            Detail = "Diagnostic detail.",
        });
        Assert.That(model.StatusText, Is.EqualTo(heading));
        Assert.That(model.EventCountText, Is.EqualTo("1 event"));
        foreach (var order in Enum.GetValues<PatternTraceOrder>())
        {
            model.SetOrder(order);
            Assert.That(model.Rows.Last().Kind, Is.EqualTo(PatternTraceRowKind.Status));
            Assert.That(model.Rows.Last().Text, Is.EqualTo(heading + " — Diagnostic detail."));
            Assert.That(EventIds(model), Is.EqualTo(new long[] { 0 }));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void GroupOperationsHaveSelectableMembersAndLoopsOnlyInOriginalOrder(bool relaxed)
    {
        var model = Model((relaxed ? "#order relaxed\n" : "") + """
            for (int i = 0; i < 2; i++)
            {
                using var group = NewNoteGroup();
                group += NoteVirtual(i * 6, _O(17));
                group += NoteVirtual(i * 6, _O(18));
                group.Off(i * 6 + 1);
            }
            """);
        Assert.That(model.Trace.Status, Is.EqualTo(PatternGenerationTraceStatus.Completed), model.Trace.Detail);
        var headers = model.Rows.Where(r => r.Kind == PatternTraceRowKind.GroupOperation).ToArray();
        Assert.That(headers.Length, Is.EqualTo(2));
        Assert.That(headers.Select(h => h.Text).Distinct().Count(), Is.EqualTo(2));
        Assert.That(model.Rows.Count(r => r.Kind == PatternTraceRowKind.GroupCreation), Is.EqualTo(2));
        Assert.That(model.Rows.Count(r => r.Kind == PatternTraceRowKind.Transfer), Is.EqualTo(4));
        Assert.That(model.Rows.Any(r => r.Kind == PatternTraceRowKind.LoopMarker), Is.True);
        model.SelectGroupOperation(headers[0].InvocationId!.Value);
        Assert.That(model.SelectedOccurrenceIds, Is.EqualTo(new long[] { 2, 3 }));
        Assert.That(model.SelectedSourceSpans.Count, Is.EqualTo(1));
        model.SetOrder(PatternTraceOrder.PlaybackOrderByChannel);
        var channels = model.Rows.Where(r => r.Kind == PatternTraceRowKind.ChannelHeader).ToArray();
        Assert.That(channels.Length, Is.EqualTo(4));
        Assert.That(channels.Select(r => r.Text).Distinct().Count(), Is.EqualTo(4));
        Assert.That(channels.Select(r => r.Text), Is.All.StartsWith("Virtual channel — line"));
        Assert.That(channels.Select(r => r.Target!.Value.VirtualIdentity.Slot).Distinct().Count(), Is.EqualTo(2));
        Assert.That(model.SelectedOccurrenceIds, Is.EqualTo(new long[] { 2, 3 }));
        Assert.That(model.Rows.Any(r => r.Kind == PatternTraceRowKind.LoopMarker
            || r.Kind == PatternTraceRowKind.GroupOperation), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DirectGroupTransferFollowsStartInOriginalProjection(bool relaxed)
    {
        var model = Model((relaxed ? "#order relaxed\n" : "") + """
            using var group = NewNoteGroup();
            group += NoteVirtual(0, _O(17));
            group.Off(4);
            """);
        Assert.That(model.Trace.Status, Is.EqualTo(PatternGenerationTraceStatus.Completed), model.Trace.Detail);
        Assert.That(model.Rows.Select(r => r.Kind), Is.EqualTo(new[] {
            PatternTraceRowKind.GroupCreation, PatternTraceRowKind.Event,
            PatternTraceRowKind.Transfer, PatternTraceRowKind.GroupOperation,
            PatternTraceRowKind.Event }));
        model.SetOrder(PatternTraceOrder.PlaybackOrderByChannel);
        var header = model.Rows.Single(r => r.Kind == PatternTraceRowKind.ChannelHeader);
        Assert.That(header.SourceSpan, Is.EqualTo(model.Trace.GetVirtualOrigins().Single().CreationSpan));
    }

    [Test]
    public void NavigationSelectsAuthoredCallsEvenIfTheyDoNotEmitAndOtherwisePlacesCaret()
    {
        const string source = "#order relaxed\r\nNote(0, 0, _O(17));\r\nvar pitch = Semitone(7);\r\nif (false) Off(4, 0);\r\nCut(8, 0);\r\n";
        var model = Model(source);
        int note = source.IndexOf("Note(", StringComparison.Ordinal);
        int token = source.IndexOf("_O(", StringComparison.Ordinal);
        int off = source.IndexOf("Off(", StringComparison.Ordinal);
        int helper = source.IndexOf("Semitone(", StringComparison.Ordinal);
        int cut = source.IndexOf("Cut(", StringComparison.Ordinal);
        Assert.That(model.Navigate(source, note + 1), Is.EqualTo(new PatternTraceNavigation(note, "Note(0, 0, _O(17))".Length)));
        Assert.That(model.Navigate(source, token + 1), Is.EqualTo(new PatternTraceNavigation(note, "Note(0, 0, _O(17))".Length)));
        Assert.That(model.Navigate(source, off + 2), Is.EqualTo(new PatternTraceNavigation(off, "Off(4, 0)".Length)));
        Assert.That(model.Navigate(source, helper + 2), Is.EqualTo(new PatternTraceNavigation(helper, "Semitone(7)".Length)));
        Assert.That(model.Navigate(source, cut + 2), Is.EqualTo(new PatternTraceNavigation(cut, "Cut(8, 0)".Length)));
        Assert.That(model.Navigate(source, 0), Is.EqualTo(new PatternTraceNavigation(0, 0)));
        Assert.That(model.Navigate(source, source.Length), Is.EqualTo(new PatternTraceNavigation(source.Length, 0)));
        Assert.That(model.Navigate(source + " ", note), Is.Null);
    }

    [TestCase("using var group = NewNoteGroup();", "NewNoteGroup()", 2, "NewNoteGroup()")]
    [TestCase("group += NoteVirtual(0, _O(17));", "+=", 0, "group += NoteVirtual(0, _O(17))")]
    [TestCase("group += NoteVirtual(0, _O(17));", "NoteVirtual(", 2, "NoteVirtual(0, _O(17))")]
    [TestCase("group += NoteVirtual(0, _O(17));", "_O(", 1, "_O(17)")]
    [TestCase("note.Dispose();", "Dispose", 2, "note.Dispose()")]
    [TestCase("pitch = Random();", "pitch", 1, "pitch = Random()")]
    [TestCase("pitch = Random();", "Random", 1, "Random()")]
    [TestCase("pitch *= 2;", "*=", 0, "pitch *= 2")]
    [TestCase("Cent(Octave(2) + Semitone(3));", "Cent", 1, "Cent(Octave(2) + Semitone(3))")]
    [TestCase("Cent(Octave(2) + Semitone(3));", "Octave", 1, "Octave(2)")]
    [TestCase("Cent(Octave(2) + Semitone(3));", "Semitone", 1, "Semitone(3)")]
    [TestCase("if (false) FutureUserFunction(1);", "FutureUserFunction", 2, "FutureUserFunction(1)")]
    [TestCase("var values = rows.Where(row => row > 0).ToList();", "ToList", 1, "rows.Where(row => row > 0).ToList()")]
    [TestCase("var values = rows.Where(row => row > 0).ToList();", "Where", 1, "rows.Where(row => row > 0)")]
    public void SyntaxNavigationDoesNotRequireExecutionOrBinding(string source, string hit, int delta, string expected)
    {
        int offset = source.IndexOf(hit, StringComparison.Ordinal) + delta;
        int start = source.IndexOf(expected, StringComparison.Ordinal);
        Assert.That(PatternGenerationTracePresentation.NavigateSource(source, offset),
            Is.EqualTo(new PatternTraceNavigation(start, expected.Length)));
    }

    [Test]
    public void CapturedEventSpanSubsumesNestedUtilityCallsForListAndNavigation()
    {
        const string source = "Note(0, 0, _O(17), Semitone(7));";
        var model = Model(source);
        model.SelectOccurrences(new long[] { 0 });
        var span = model.SelectedSourceSpans.Single();
        Assert.That(source.Substring(span.Start, span.Length), Is.EqualTo(source.TrimEnd(';')));
        int helper = source.IndexOf("Semitone", StringComparison.Ordinal);
        Assert.That(model.Navigate(source, helper + 1),
            Is.EqualTo(new PatternTraceNavigation(0, source.TrimEnd(';').Length)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EventNavigationTakesPriorityOnlyInsideTheMappedEvent(bool relaxed)
    {
        string source = (relaxed ? "#order relaxed\n" : "") + """
            using var group = NewNoteGroup();
            group += NoteVirtual(0, _O(17), Octave(2));
            group.Off(4);
            var pitch = Cent(Octave(2) + Semitone(3));
            """;
        var model = Model(source);
        Assert.That(model.Trace.Status, Is.EqualTo(PatternGenerationTraceStatus.Completed), model.Trace.Detail);
        void Check(string clicked, string expected, int start = 0)
        {
            int offset = source.IndexOf(clicked, start, StringComparison.Ordinal);
            int target = source.IndexOf(expected, start, StringComparison.Ordinal);
            Assert.That(model.Navigate(source, offset), Is.EqualTo(new PatternTraceNavigation(target, expected.Length)), clicked);
        }
        Check("+=", "group += NoteVirtual(0, _O(17), Octave(2))");
        Check("NoteVirtual", "NoteVirtual(0, _O(17), Octave(2))");
        Check("_O", "NoteVirtual(0, _O(17), Octave(2))");
        Check("Octave", "NoteVirtual(0, _O(17), Octave(2))");
        int standalone = source.IndexOf("Cent", StringComparison.Ordinal);
        Check("Cent", "Cent(Octave(2) + Semitone(3))", standalone);
        Check("Octave", "Octave(2)", standalone);
        Check("Semitone", "Semitone(3)", standalone);
    }

    [TestCase("var pitch = Semitone(7);", "0 events")]
    [TestCase("Note(0, 0, _O(17));", "1 event")]
    [TestCase("Note(0, 0, _O(17)); Off(1, 0);", "2 events")]
    public void CompletedTraceHasOnlyEventCountAndNoStatusRow(string source, string count)
    {
        var model = Model(source);
        Assert.That(model.Trace.Status, Is.EqualTo(PatternGenerationTraceStatus.Completed), model.Trace.Detail);
        Assert.That(model.EventCountText, Is.EqualTo(count));
        Assert.That(model.StatusText, Is.Empty);
        foreach (var order in Enum.GetValues<PatternTraceOrder>())
        {
            model.SetOrder(order);
            Assert.That(model.Rows.Any(r => r.Kind == PatternTraceRowKind.Status), Is.False);
        }
    }

    [Test]
    public void GlobalAndBroadcastTargetsNeverFabricateIndividualChannels()
    {
        var model = Model("""
            #order relaxed
            Tempo(0, 125);
            Speed(0, 6);
            OffVirtualInScope(4);
            CutAllVirtual(5);
            """);
        Assert.That(model.Trace.Status, Is.EqualTo(PatternGenerationTraceStatus.Completed), model.Trace.Detail);
        model.SetOrder(PatternTraceOrder.PlaybackOrderByChannel);
        Assert.That(model.Rows.Where(r => r.Kind == PatternTraceRowKind.ChannelHeader).Select(r => r.Text),
            Is.EqualTo(new[] { "Global controls", "Virtual channels in scope", "All virtual channels" }));
        Assert.That(EventIds(model).Length, Is.EqualTo(4));
    }

    [Test]
    public void InvalidSelectionCannotLeaveStalePrimary()
    {
        var model = Model("Note(0, 0, _O(17));");
        model.SelectOccurrences(new long[] { 0, 0, 123 }, 123);
        Assert.That(model.SelectedOccurrenceIds, Is.EqualTo(new long[] { 0 }));
        Assert.That(model.PrimaryOccurrenceId, Is.EqualTo(0));
        model.SelectOccurrences(new long[] { 123 });
        Assert.That(model.SelectedOccurrenceIds, Is.Empty);
        Assert.That(model.PrimaryOccurrenceId, Is.Null);
        Assert.That(model.PrimaryRowIndex, Is.EqualTo(-1));
        Assert.That(model.SelectedSourceSpans, Is.Empty);
    }
}
