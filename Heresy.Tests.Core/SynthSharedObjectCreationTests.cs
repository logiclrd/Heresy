using System;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SynthSharedObjectCreationTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void CreationUndoRedoPublishesOneCoherentGraphAndMembershipChange(bool filter)
    {
        SongDocument song = new();
        var original = new FmSynthGraph([new FmConstantNode(0, .5),
            filter ? (FmSynthNode)new FmFilterNode(1) : new FmEnvelopeNode(1, ObjectId.None)], 1);
        var synth = new FmSynthDefinition(song.AllocateObjectId(), "Synth", original);
        song.Add(synth);
        var section = song.GetSectionRoot(filter ? SongTreeSection.Filters : SongTreeSection.Envelopes);
        SongTreeFolder folder = new("Nested");
        section.Children.Add(folder);
        SongObject sibling = filter
            ? new FilterDefinition(song.AllocateObjectId(), "Sibling")
            : new NodeEnvelopeDefinition(song.AllocateObjectId(), "Sibling");
        song.Add(sibling, destinationFolder: folder);
        ObjectId id = song.NextUnallocatedObjectId;
        SongObject candidate = filter ? new FilterDefinition(id, "New")
            : new NodeEnvelopeDefinition(id, "New");
        FmSynthNode assigned = candidate is FilterDefinition definition
            ? new FmFilterNode(1, configuration: new FilterInstance(definition))
            : new FmEnvelopeNode(1, id);
        var replacement = new FmSynthGraph([original.Nodes[0], assigned], 1);
        string before = SongDocumentJson.SerializeAuthoringSnapshot(song);
        uint revision = song.DocumentRevision, audio = song.AudioRevision;
        var edit = song.PrepareSynthSharedObjectCreation(synth, candidate, folder);
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(song), Is.EqualTo(before));
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        int notifications = 0;
        bool expectedPresent = true;
        song.Changed += (_, args) =>
        {
            ++notifications;
            Assert.That(args.AffectsAudio, Is.True);
            Assert.That(song.Objects.ContainsKey(id), Is.EqualTo(expectedPresent));
            Assert.That(folder.Children.OfType<SongTreeObject>().Any(node => node.ObjectId == id),
                Is.EqualTo(expectedPresent));
            Assert.That(synth.Graph, Is.SameAs(expectedPresent ? replacement : original));
        };
        edit.Transition(true, song.DocumentRevision, original, replacement, []);
        Assert.That(song.Objects[id], Is.SameAs(candidate));
        var placement = folder.Children[1];
        string created = SongDocumentJson.SerializeAuthoringSnapshot(song);
        Assert.That(song.NextUnallocatedObjectId.Value, Is.EqualTo(id.Value + 1));
        expectedPresent = false;
        edit.Transition(false, song.DocumentRevision, replacement, original, []);
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(id));
        Assert.That(song.Tombstones.ContainsKey(id), Is.False);
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(song), Is.EqualTo(before));
        expectedPresent = true;
        edit.Transition(true, song.DocumentRevision, original, replacement, []);
        Assert.That(song.Objects[id], Is.SameAs(candidate));
        Assert.That(folder.Children[1], Is.SameAs(placement));
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(song), Is.EqualTo(created));
        Assert.That(song.DocumentRevision, Is.EqualTo(revision + 3));
        Assert.That(song.AudioRevision, Is.EqualTo(audio + 3));
        Assert.That(notifications, Is.EqualTo(3));
    }

    [Test]
    public void StaleRevisionWrongAssignmentAndUnexpectedReferenceRefuseBeforeMutation()
    {
        SongDocument song = new();
        var original = new FmSynthGraph([new FmEnvelopeNode(0, ObjectId.None)], 0);
        var synth = new FmSynthDefinition(song.AllocateObjectId(), "Synth", original);
        song.Add(synth);
        var other = new FmSynthDefinition(song.AllocateObjectId(), "Other", original);
        song.Add(other);
        var candidate = new NodeEnvelopeDefinition(song.NextUnallocatedObjectId, "New");
        var replacement = new FmSynthGraph([new FmEnvelopeNode(0, candidate.Id)], 0);
        var edit = song.PrepareSynthSharedObjectCreation(synth, candidate);
        string before = SongDocumentJson.SerializeAuthoringSnapshot(song);
        uint revision = song.DocumentRevision;
        Assert.Throws<InvalidOperationException>(() =>
            edit.Transition(true, revision - 1, original, replacement, []));
        Assert.Throws<InvalidOperationException>(() =>
            edit.Transition(true, revision, original, original, []));
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(song), Is.EqualTo(before));
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        edit.Transition(true, revision, original, replacement, []);
        other.Graph = replacement;
        song.MarkChanged(true);
        string shared = SongDocumentJson.SerializeAuthoringSnapshot(song);
        revision = song.DocumentRevision;
        Assert.Throws<InvalidOperationException>(() =>
            edit.Transition(false, revision, replacement, original, []));
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(song), Is.EqualTo(shared));
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        Assert.That(song.Objects[candidate.Id], Is.SameAs(candidate));
    }
}
