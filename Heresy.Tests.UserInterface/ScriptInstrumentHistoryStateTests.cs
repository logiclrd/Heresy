using System;
using System.Collections.Generic;

using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;

using NUnit.Framework;
using State = Heresy.UserInterface.Documents.ScriptInstrumentHistoryState;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptInstrumentHistoryStateTests
{
    private static State.ExpressionDraft Draft(string text) => new(text, text.Length, text.Length, text.Length);
    private static State.ExpressionBuffers Applied(ScriptInstrumentDefinition target)
        => new(Draft(target.Source), Draft(target.PitchExpression), Draft(target.NnaExpression));

    [Test]
    public void ThreeDraftsAndTwoPromotionGroupsUseOneChronologicalCursor()
    {
        DocumentWorkspace work = new();
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script", "-1");
        State.ExpressionBuffers buffer = Applied(instrument);
        State.Location focus = new(State.EditorField.Selector);
        uint revision = work.Document.AudioRevision;
        State Capture() => State.Capture(work, instrument, buffer, focus);
        void Restore(State state)
        {
            state.RestoreAuthored(work, instrument);
            buffer = state.Buffers;
            focus = state.Focus;
        }
        List<Action> ticks = [];
        using var history = new EditorHistorySession<State>(Capture, Restore,
            (_, callback) => { ticks.Add(callback); return new Noop(); },
            error => Assert.Fail(error.Message), State.Comparer,
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (work.Document, work.Document.DocumentRevision)));

        history.Edit(EditorEditBoundary.Inactivity, () =>
        {
            buffer = buffer with { Selector = new("0", 1, 1, 0) };
            return true;
        });
        history.Flush();
        history.Edit(EditorEditBoundary.Inactivity, () =>
        {
            buffer = buffer with { Pitch = Draft("2.0") };
            focus = new(State.EditorField.Pitch);
            return true;
        });
        history.Flush();
        history.Edit(EditorEditBoundary.Inactivity, () =>
        {
            buffer = buffer with { Nna = Draft("InstrumentNnaAction.Fade") };
            focus = new(State.EditorField.Nna);
            return true;
        });
        history.Flush();
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));

        history.Edit(EditorEditBoundary.Discrete, () =>
        {
            ScriptInstrumentDocumentEditor.SetExpressions(work, instrument,
                buffer.Selector.Text, buffer.Pitch.Text);
            return true;
        });
        history.Edit(EditorEditBoundary.Discrete, () =>
        {
            ScriptInstrumentDocumentEditor.SetNnaExpression(work, instrument, buffer.Nna.Text,
                TimeSpan.FromMilliseconds(250));
            return true;
        });
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 2));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(instrument.NnaExpression, Is.EqualTo("InstrumentNnaAction.Inherit"));
        Assert.That(instrument.NnaFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(100)));
        Assert.That(buffer.Nna.Text, Is.EqualTo("InstrumentNnaAction.Fade"));
        Assert.That(instrument.Source, Is.EqualTo("0"));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(instrument.Source, Is.EqualTo("-1"));
        Assert.That(instrument.PitchExpression, Is.EqualTo("1.0"));
        Assert.That(buffer.Selector.Text, Is.EqualTo("0"));
        Assert.That(buffer.Pitch.Text, Is.EqualTo("2.0"));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 4));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(buffer.Nna.Text, Is.EqualTo(instrument.NnaExpression));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(buffer.Pitch.Text, Is.EqualTo("1.0"));
        Assert.That(buffer.Selector, Is.EqualTo(new State.ExpressionDraft("0", 1, 1, 0)));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(buffer.Selector.Text, Is.EqualTo("-1"));
        Assert.That(history.CanUndo, Is.False);
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 4));
        for (int i = 0; i < 5; i++) Assert.That(history.TryRedo(), Is.True);
        Assert.That(instrument.Source, Is.EqualTo("0"));
        Assert.That(instrument.PitchExpression, Is.EqualTo("2.0"));
        Assert.That(instrument.NnaExpression, Is.EqualTo("InstrumentNnaAction.Fade"));
        Assert.That(instrument.NnaFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 6));
    }

    [Test]
    public void FullToneOrderingAndDormantOverridesReplayWithoutAliasing()
    {
        DocumentWorkspace work = new();
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script", "0");
        var source = FmSynthDocumentEditor.CreateFmSynth(work, "Source");
        var env = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Envelope");
        var filter = FilterDocumentEditor.CreateFilter(work, "Filter");
        var use = new FilterInstance(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        var originalStage = filter.GetStage(1);
        int next = filter.NextStageIdForPersistence;
        var generations = filter.StageGenerationsForPersistence;
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id, 1.5,
            volumeEnvelopeId: env.Id, pitchEnvelopeId: env.Id,
            panningEnvelopeId: env.Id, filterEnvelopeId: env.Id, filterConfiguration: use,
            nna: new InstrumentNnaSetting(InstrumentNnaAction.Fade, TimeSpan.FromMilliseconds(300)));
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id, 2.0);
        var before = State.Capture(work, instrument, Applied(instrument), new(State.EditorField.ToneList, 0));
        var initialUse = instrument.ToneSpecifications[0].FilterConfiguration!;
        var second = instrument.ToneSpecifications[1];
        Assert.That(initialUse.GetOverrides(1), Is.Empty);
        Assert.That(initialUse.HasSameHistoryOverrides(use), Is.True);
        ScriptInstrumentDocumentEditor.RemoveTone(work, instrument, 0);
        var after = State.Capture(work, instrument, Applied(instrument), new(State.EditorField.ToneList, 0));
        uint revision = work.Document.AudioRevision;
        Assert.That(before.RestoreAuthored(work, instrument), Is.True);
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
        Assert.That(instrument.ToneSpecifications.Count, Is.EqualTo(2));
        var restored = instrument.ToneSpecifications[0];
        Assert.That(restored.SourceId, Is.EqualTo(source.Id));
        Assert.That(restored.PitchMultiplier, Is.EqualTo(1.5));
        Assert.That(restored.VolumeEnvelopeId, Is.EqualTo(env.Id));
        Assert.That(restored.PitchEnvelopeId, Is.EqualTo(env.Id));
        Assert.That(restored.PanningEnvelopeId, Is.EqualTo(env.Id));
        Assert.That(restored.FilterEnvelopeId, Is.EqualTo(env.Id));
        Assert.That(restored.Nna, Is.EqualTo(new InstrumentNnaSetting(InstrumentNnaAction.Fade,
            TimeSpan.FromMilliseconds(300))));
        Assert.That(restored.FilterConfiguration, Is.Not.SameAs(initialUse));
        Assert.That(restored.FilterConfiguration!.Definition, Is.SameAs(filter));
        Assert.That(restored.FilterConfiguration!.HasSameHistoryOverrides(use), Is.True);
        Assert.That(instrument.ToneSpecifications[1].PitchMultiplier, Is.EqualTo(second.PitchMultiplier));
        Assert.That(before.RestoreAuthored(work, instrument), Is.False);
        Assert.That(after.RestoreAuthored(work, instrument), Is.True);
        Assert.That(before.RestoreAuthored(work, instrument), Is.True);
        var again = instrument.ToneSpecifications[0].FilterConfiguration!;
        Assert.That(again, Is.Not.SameAs(restored.FilterConfiguration));
        filter.RestoreHistoricalStages([originalStage], next, generations);
        Assert.That(again.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
    }

    [Test]
    public void MetadataOnlyAndExpressionOnlyRestoreLeaveToneIdentityAlone()
    {
        DocumentWorkspace work = new();
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        var source = FmSynthDocumentEditor.CreateFmSynth(work, "Source");
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id);
        var tone = instrument.ToneSpecifications[0];
        var buffer = Applied(instrument);
        var initial = State.Capture(work, instrument, buffer, new(State.EditorField.Selector));
        var metadata = State.Capture(work, instrument, buffer with { Selector = new("-1", 0, 2, 0) },
            new(State.EditorField.ToneList, 0));
        Assert.That(initial.SameContent(metadata), Is.True);
        uint revision = work.Document.AudioRevision;
        Assert.That(initial.RestoreAuthored(work, instrument), Is.False);
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
        ScriptInstrumentDocumentEditor.SetExpressions(work, instrument, "0", "2.0");
        Assert.That(initial.RestoreAuthored(work, instrument), Is.True);
        Assert.That(instrument.ToneSpecifications[0], Is.SameAs(tone));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 2));
        Assert.That(() => initial.RestoreAuthored(new DocumentWorkspace(), instrument),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(() => State.Capture(work, instrument, buffer with { Selector = new("-1", 3, 0, 0) },
            new(State.EditorField.Selector)), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void ChangedSharedFilterRefusesReplayBeforeMutation()
    {
        DocumentWorkspace work = new();
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        var source = FmSynthDocumentEditor.CreateFmSynth(work, "Source");
        var filter = FilterDocumentEditor.CreateFilter(work, "Filter");
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id, filterConfiguration: new FilterInstance(filter));
        var before = State.Capture(work, instrument, Applied(instrument), new(State.EditorField.Selector));
        ScriptInstrumentDocumentEditor.SetExpressions(work, instrument, "0", "2.0");
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        uint revision = work.Document.AudioRevision;
        Assert.That(() => before.RestoreAuthored(work, instrument), Throws.TypeOf<InvalidOperationException>());
        Assert.That(instrument.Source, Is.EqualTo("0"));
        Assert.That(instrument.PitchExpression, Is.EqualTo("2.0"));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
    }

    private sealed class Noop : IDisposable { public void Dispose() { } }
}
