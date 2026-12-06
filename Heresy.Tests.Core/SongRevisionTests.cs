using System;
using System.Collections.Generic;

using Heresy.Core.Objects;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SongRevisionTests
{
	private sealed record Definition(string Text);
	private sealed record Metadata(string Title, ObjectId Root);
	private static readonly ObjectId A = new(1);
	private static readonly ObjectId B = new(2);
	private static readonly ObjectId C = new(3);

	private static SongRevision<Definition, Metadata> Create(
		ObjectRevision<Definition> a, ObjectRevision<Definition> b)
		=> new(new Metadata("Song", A),
			new Dictionary<ObjectId, ObjectRevision<Definition>> { [A] = a, [B] = b });

	[Test]
	public void ObjectSupersedersAreForwardOnlyAndCanSkipIntermediateLinks()
	{
		ObjectRevision<Definition> first = new(new Definition("One"));
		ObjectRevision<Definition> second = first.Supersede(new("Two"));
		ObjectRevision<Definition> third = second.Supersede(new("Three"));
		ObjectRevision<Definition> fourth = third.Supersede(new("Four"));
		Assert.That(first.Superseder, Is.SameAs(second));
		Assert.That(first.AdvanceToHead(), Is.SameAs(fourth));
		Assert.That(first.Superseder, Is.SameAs(third));
		Assert.That(second.Value.Text, Is.EqualTo("Two"));
		Assert.That(first.Value.Text, Is.EqualTo("One"));
		Assert.That(fourth.AdvanceToHead(), Is.SameAs(fourth));
		Assert.That(fourth.Superseder, Is.Null);
		Assert.Throws<InvalidOperationException>(() => first.Supersede(new("Fork")));
	}

	[Test]
	public void SongHeadAdvancesAllChangedObjectsWithoutChangingPinnedCatalogs()
	{
		ObjectRevision<Definition> a = new(new Definition("A1"));
		ObjectRevision<Definition> b = new(new Definition("B1"));
		var first = Create(a, b);
		Assert.That(first.AdvanceToHead(), Is.SameAs(first));
		var a2 = a.Supersede(new("A2"));
		var a3 = a2.Supersede(new("A3"));
		var b2 = b.Supersede(new("B2"));
		var second = first.AdvanceToHead();
		Assert.That(first.Superseder, Is.SameAs(second));
		Assert.That(second.Objects[A], Is.SameAs(a3));
		Assert.That(second.Objects[B], Is.SameAs(b2));
		Assert.That(second.Metadata, Is.SameAs(first.Metadata));
		Assert.That(first.Objects[A], Is.SameAs(a));
		Assert.That(first.TryGet(A, out Definition? old), Is.True);
		Assert.That(old!.Text, Is.EqualTo("A1"));
		Assert.That(second.TryGet(A, out Definition? latest), Is.True);
		Assert.That(latest!.Text, Is.EqualTo("A3"));
		Assert.That(second.AdvanceToHead(), Is.SameAs(second));
		Assert.That(first.AdvanceToHead(), Is.SameAs(second));
		var a4 = a3.Supersede(new("A4"));
		var third = second.AdvanceToHead();
		Assert.That(third.Objects[A], Is.SameAs(a4));
		Assert.That(third.Objects[B], Is.SameAs(b2));
		Assert.That(second.Objects[A], Is.SameAs(a3));
		Assert.That(first.AdvanceToHead(), Is.SameAs(third));
		Assert.That(first.Superseder, Is.SameAs(third));
	}

	[Test]
	public void MembershipAndMetadataChangesKeepOldCatalogsAndRejectStaleEdits()
	{
		ObjectRevision<Definition> a = new(new Definition("A"));
		ObjectRevision<Definition> b = new(new Definition("B"));
		ObjectRevision<Definition> c = new(new Definition("C"));
		var first = Create(a, b);
		var a2 = a.Supersede(new("A2"));
		Dictionary<ObjectId, ObjectRevision<Definition>> membership = new()
		{
			[A] = a, [C] = c,
		};
		var second = first.Supersede(new Metadata("Changed", C), membership);
		membership.Clear();
		Assert.That(second.Objects.Count, Is.EqualTo(2));
		Assert.That(second.Objects[A], Is.SameAs(a2));
		Assert.That(second.Objects[C], Is.SameAs(c));
		Assert.That(second.Metadata.Root, Is.EqualTo(C));
		Assert.That(first.Metadata.Root, Is.EqualTo(A));
		Assert.That(first.TryGet(B, out Definition? removed), Is.True);
		Assert.That(removed, Is.SameAs(b.Value));
		Assert.That(second.TryGet(B, out _), Is.False);
		Assert.That(first.TryGet(C, out _), Is.False);
		Assert.Throws<InvalidOperationException>(() => first.Supersede(first.Metadata, first.Objects));
		b.Supersede(new("Detached B"));
		Assert.That(first.AdvanceToHead(), Is.SameAs(second));
		Assert.That(second.Objects.ContainsKey(B), Is.False);
	}

	[Test]
	public void FailedMembershipEditDoesNotPublishPartialSong()
	{
		ObjectRevision<Definition> a = new(new Definition("A"));
		ObjectRevision<Definition> b = new(new Definition("B"));
		var first = Create(a, b);
		KeyValuePair<ObjectId, ObjectRevision<Definition>>[] duplicate =
			[new(A, a), new(A, b)];
		Assert.Throws<ArgumentException>(() => first.Supersede(first.Metadata, duplicate));
		Assert.That(first.Superseder, Is.Null);
		Assert.That(first.AdvanceToHead(), Is.SameAs(first));
	}

	[Test]
	public void UnchangedHeadAndPinnedLookupAllocateNothing()
	{
		ObjectRevision<Definition> a = new(new Definition("A"));
		ObjectRevision<Definition> b = new(new Definition("B"));
		var first = Create(a, b);
		for (int i = 0; i < 256; i++)
		{
			_ = first.AdvanceToHead();
			_ = first.TryGet(A, out _);
		}
		long before = GC.GetAllocatedBytesForCurrentThread();
		var current = first;
		Definition? last = null;
		for (int i = 0; i < 1024; i++)
		{
			current = current.AdvanceToHead();
			_ = current.TryGet(A, out last);
		}
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(current, Is.SameAs(first));
		Assert.That(last, Is.SameAs(a.Value));
		Assert.That(allocated, Is.Zero);
	}
}
