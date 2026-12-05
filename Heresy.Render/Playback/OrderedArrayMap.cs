using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Heresy.Render.Playback;

/// <summary>
/// Single-owner sorted map for traversal-heavy playback state. Keys and values
/// occupy parallel dense arrays. Spans are valid only until the next mutation;
/// callers must not mutate the map while traversing them. No iterator, locking,
/// or allocation on reads; capacity growth is an explicit structural cost.
/// </summary>
public sealed class OrderedArrayMap<TKey, TValue> where TKey : notnull
{
    private TKey[] _keys;
    private TValue[] _values;
    private int _count;
    private readonly IComparer<TKey> _comparer;

    public OrderedArrayMap(int capacity = 0, IComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _comparer = comparer ?? Comparer<TKey>.Default;
        _keys = capacity == 0 ? [] : new TKey[capacity];
        _values = capacity == 0 ? [] : new TValue[capacity];
    }

    public int Count => _count;
    public int Capacity => _keys.Length;
    public ReadOnlySpan<TKey> Keys => _keys.AsSpan(0, _count);
    public ReadOnlySpan<TValue> Values => _values.AsSpan(0, _count);

    // Concrete foreach pattern, not IEnumerable: no boxing or iterator
    // object. Like the spans, traversal requires no structural mutation.
    public Enumerator GetEnumerator() => new(this);

    public struct Enumerator
    {
        private readonly OrderedArrayMap<TKey, TValue> _map;
        private int _index;

        internal Enumerator(OrderedArrayMap<TKey, TValue> map)
        {
            _map = map;
            _index = -1;
        }

        public bool MoveNext() => ++_index < _map._count;

        public KeyValuePair<TKey, TValue> Current
            => new(_map._keys[_index], _map._values[_index]);
    }

    public void EnsureCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        if (capacity <= Capacity)
            return;
        int grown = (int)Math.Min(Array.MaxLength, Math.Max(4L, (long)Capacity * 2));
        int size = Math.Max(capacity, grown);
        // Publish only once both allocations and copies succeed.
        var keys = new TKey[size];
        var values = new TValue[size];
        Array.Copy(_keys, keys, _count);
        Array.Copy(_values, values, _count);
        _keys = keys;
        _values = values;
    }

    private int Find(TKey key)
        => Array.BinarySearch(_keys, 0, _count, key, _comparer);

    public bool ContainsKey(TKey key) => Find(key) >= 0;

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        int index = Find(key);
        if (index >= 0)
        {
            value = _values[index];
            return true;
        }
        value = default;
        return false;
    }

    public TValue this[TKey key]
    {
        get => TryGetValue(key, out TValue? value)
            ? value : throw new KeyNotFoundException();
        set
        {
            int index = Find(key);
            if (index >= 0)
                _values[index] = value;
            else
                InsertAt(~index, key, value);
        }
    }

    public void Add(TKey key, TValue value)
    {
        int index = Find(key);
        if (index >= 0)
            throw new ArgumentException("Key already exists.", nameof(key));
        InsertAt(~index, key, value);
    }

    private void InsertAt(int index, TKey key, TValue value)
    {
        EnsureCapacity(checked(_count + 1));
        int tail = _count - index;
        if (tail != 0)
        {
            Array.Copy(_keys, index, _keys, index + 1, tail);
            Array.Copy(_values, index, _values, index + 1, tail);
        }
        _keys[index] = key;
        _values[index] = value;
        _count++;
    }

    public bool Remove(TKey key) => Remove(key, out _);

    public bool Remove(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        int index = Find(key);
        if (index < 0)
        {
            value = default;
            return false;
        }
        value = _values[index];
        int tail = --_count - index;
        if (tail != 0)
        {
            Array.Copy(_keys, index + 1, _keys, index, tail);
            Array.Copy(_values, index + 1, _values, index, tail);
        }
        // Never retain stale references in free capacity.
        _keys[_count] = default!;
        _values[_count] = default!;
        return true;
    }

    public void Clear()
    {
        Array.Clear(_keys, 0, _count);
        Array.Clear(_values, 0, _count);
        _count = 0;
    }
}
