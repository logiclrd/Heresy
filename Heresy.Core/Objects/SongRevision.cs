using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Heresy.Core.Objects;

/// <summary>
/// Complete logical song catalog of pinned object revisions plus immutable
/// song-level metadata. Payloads must be transitively immutable. This
/// primitive does not yet replace the mutable SongDocument model.
/// </summary>
/// <remarks>
/// Playback reads this exact catalog and metadata, never the superseder
/// links. All HEAD advancement and publication belong to the serialized
/// authoring thread, between completed edit transactions. A snapshot of
/// current HEAD is simply a reference to it.
/// </remarks>
public sealed class SongRevision<TDefinition, TMetadata>
	where TDefinition : class
	where TMetadata : class
{
	private readonly Dictionary<ObjectId, ObjectRevision<TDefinition>> _objects;
	private object? _preparedResource;

	public SongRevision(TMetadata metadata,
		IEnumerable<KeyValuePair<ObjectId, ObjectRevision<TDefinition>>> objects)
		: this(metadata, CopyMembership(objects, advance: false))
	{
	}

	private SongRevision(TMetadata metadata,
		Dictionary<ObjectId, ObjectRevision<TDefinition>> ownedObjects)
	{
		Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
		_objects = ownedObjects;
		Objects = new ReadOnlyDictionary<ObjectId, ObjectRevision<TDefinition>>(_objects);
	}

	public TMetadata Metadata { get; }

	public IReadOnlyDictionary<ObjectId, ObjectRevision<TDefinition>> Objects { get; }

	public SongRevision<TDefinition, TMetadata>? Superseder { get; private set; }

	/// <summary>
	/// Optional immutable derived preparation, owned by this exact revision.
	/// A closed revision type has one preparation resource type. Publication
	/// is write-once and thread-safe; it cannot alter authored data or HEAD.
	/// A successor starts with an empty slot. No registry or predecessor pin.
	/// </summary>
	public TResource? GetPreparedResource<TResource>() where TResource : class
	{
		object? resource = Volatile.Read(ref _preparedResource);
		return resource is null ? null : resource as TResource
			?? throw new InvalidOperationException("Unexpected revision preparation resource type.");
	}

	/// <summary>Publish only a fully constructed immutable resource for
	/// this exact revision, off producer. Concurrent equivalent preparation
	/// returns the winning resource without replacing it.</summary>
	public TResource PublishPreparedResource<TResource>(TResource resource) where TResource : class
	{
		ArgumentNullException.ThrowIfNull(resource);
		object? prior = Interlocked.CompareExchange(ref _preparedResource, resource, null);
		return prior is null ? resource : prior as TResource
			?? throw new InvalidOperationException("Unexpected revision preparation resource type.");
	}

	/// <summary>Resolve the exact pinned definition, never the authoring HEAD.</summary>
	public bool TryGet(ObjectId id, [NotNullWhen(true)] out TDefinition? definition)
	{
		if (_objects.TryGetValue(id, out ObjectRevision<TDefinition>? revision))
		{
			definition = revision.Value;
			return true;
		}
		definition = null;
		return false;
	}

	/// <summary>
	/// Authoring only. Publish an explicit song-level edit (membership and/or
	/// metadata), with exactly the supplied object membership. Resolve each
	/// member to its current object HEAD. No stale song may fork the chain.
	/// The supplied collection is copied; subsequent caller changes cannot
	/// alter the catalog. Call only at a completed transaction boundary.
	/// </summary>
	public SongRevision<TDefinition, TMetadata> Supersede(
		TMetadata metadata,
		IEnumerable<KeyValuePair<ObjectId, ObjectRevision<TDefinition>>> objects)
	{
		if (Superseder is not null)
			throw new InvalidOperationException("Cannot supersede a stale song revision.");
		ArgumentNullException.ThrowIfNull(metadata);
		Dictionary<ObjectId, ObjectRevision<TDefinition>> membership = CopyMembership(objects, advance: true);
		SongRevision<TDefinition, TMetadata> next = new(metadata, membership);
		Superseder = next;
		return next;
	}

	/// <summary>
	/// Authoring only. Follow existing song superseders first, then inspect
	/// every current member for object superseders. Return the same song
	/// if nothing changed. Otherwise shallow-copy the references once and
	/// publish a successor. Never copy object payloads or visit references
	/// between definitions. No allocation on the unchanged path.
	/// </summary>
	public SongRevision<TDefinition, TMetadata> AdvanceToHead()
	{
		SongRevision<TDefinition, TMetadata> current = this;
		while (current.Superseder is { } next)
		{
			if (next.Superseder is { } successor)
			{
				current.Superseder = successor;
				next = successor;
			}
			current = next;
		}

		Dictionary<ObjectId, ObjectRevision<TDefinition>>? updated = null;
		foreach ((ObjectId id, ObjectRevision<TDefinition> revision) in current._objects)
		{
			ObjectRevision<TDefinition> head = revision.AdvanceToHead();
			if (ReferenceEquals(head, revision))
				continue;
			updated ??= new(current._objects);
			updated[id] = head;
		}
		if (updated is null)
			return current;

		SongRevision<TDefinition, TMetadata> result = new(current.Metadata, updated);
		current.Superseder = result;
		return result;
	}

	private static Dictionary<ObjectId, ObjectRevision<TDefinition>> CopyMembership(
		IEnumerable<KeyValuePair<ObjectId, ObjectRevision<TDefinition>>> objects, bool advance)
	{
		ArgumentNullException.ThrowIfNull(objects);
		Dictionary<ObjectId, ObjectRevision<TDefinition>> result = [];
		foreach ((ObjectId id, ObjectRevision<TDefinition> revision) in objects)
		{
			if (id.IsNone)
				throw new ArgumentException("Catalog members must have a nonzero ObjectId.", nameof(objects));
			ArgumentNullException.ThrowIfNull(revision);
			result.Add(id, advance ? revision.AdvanceToHead() : revision);
		}
		return result;
	}
}
