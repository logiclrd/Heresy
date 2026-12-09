using System;

namespace Heresy.Core.Objects;

/// <summary>
/// One immutable authored value and its authoring-only forward revision link.
/// T must be transitively immutable after publication; this wrapper does not
/// freeze mutable payloads. Playback reads Value, never follows Superseder.
/// </summary>
/// <remarks>
/// Supersede and AdvanceToHead are confined to the serialized authoring
/// thread. Forward links may be shortened without changing authored data.
/// No predecessor links, registry or explicit reference counting.
/// </remarks>
public sealed class ObjectRevision<T> where T : class
{
	public ObjectRevision(T value)
		=> Value = value ?? throw new ArgumentNullException(nameof(value));

	public T Value { get; }

	public ObjectRevision<T>? Superseder { get; private set; }

	/// <summary>Commit a new detached value. A stale edit cannot fork HEAD.</summary>
	public ObjectRevision<T> Supersede(T value)
	{
		if (Superseder is not null)
			throw new InvalidOperationException("Cannot supersede a stale object revision.");
		ObjectRevision<T> next = new(value);
		Superseder = next;
		return next;
	}

	/// <summary>Authoring only: find HEAD, opportunistically skipping one
	/// intermediate link at each visited node. No allocations.</summary>
	public ObjectRevision<T> AdvanceToHead()
	{
		ObjectRevision<T> current = this;
		while (current.Superseder is { } next)
		{
			if (next.Superseder is { } successor)
			{
				current.Superseder = successor;
				next = successor;
			}
			current = next;
		}
		return current;
	}
}
