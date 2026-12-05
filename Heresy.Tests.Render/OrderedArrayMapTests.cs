using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Render.Playback;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class OrderedArrayMapTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void RandomMutationsMatchSortedDictionary(bool reverse)
    {
        IComparer<(long, int)> comparer = reverse
            ? Comparer<(long, int)>.Create((a, b) => b.CompareTo(a))
            : Comparer<(long, int)>.Default;
        var reference = new SortedDictionary<(long, int), string>(comparer);
        var actual = new OrderedArrayMap<(long, int), string>(comparer: comparer);
        Random random = new(193);
        for (int step = 0; step < 12000; step++)
        {
            var key = ((long)random.Next(12), random.Next(32));
            switch (random.Next(6))
            {
                case 0:
                case 1:
                    actual[key] = reference[key] = step.ToString();
                    break;
                case 2:
                    Assert.That(actual.Remove(key, out string? removed),
                        Is.EqualTo(reference.Remove(key, out string? expected)));
                    Assert.That(removed, Is.EqualTo(expected));
                    break;
                case 3:
                    if (reference.ContainsKey(key))
                        Assert.Throws<ArgumentException>(() => actual.Add(key, "duplicate"));
                    else
                    {
                        reference.Add(key, "added");
                        actual.Add(key, "added");
                    }
                    break;
                case 4:
                    Assert.That(actual.TryGetValue(key, out string? value),
                        Is.EqualTo(reference.TryGetValue(key, out string? oracle)));
                    Assert.That(value, Is.EqualTo(oracle));
                    break;
                case 5:
                    if (step % 127 == 0)
                    {
                        actual.Clear();
                        reference.Clear();
                    }
                    break;
            }
            Assert.That(actual.Count, Is.EqualTo(reference.Count));
            Assert.That(actual.Keys.ToArray(), Is.EqualTo(reference.Keys.ToArray()));
            Assert.That(actual.Values.ToArray(), Is.EqualTo(reference.Values.ToArray()));
            int index = 0;
            foreach (var pair in actual)
            {
                Assert.That(pair.Key, Is.EqualTo(actual.Keys[index]));
                Assert.That(pair.Value, Is.EqualTo(actual.Values[index]));
                index++;
            }
            Assert.That(index, Is.EqualTo(reference.Count));
        }
    }

    [TestCase(0)]
    [TestCase(8)]
    [TestCase(128)]
    [TestCase(4096)]
    public void ReservedTraversalAndMutationAllocateNothing(int count)
    {
        var actual = new OrderedArrayMap<int, int>(count + 1);
        for (int i = 0; i < count; i++)
            actual.Add(i * 2, i);
        // Warm identical call paths, including comparer initialization.
        long expected = Exercise(actual, count);
        Exercise(actual, count);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long sum = Exercise(actual, count);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(expected));
        Assert.That(bytes, Is.Zero);
        Assert.That(actual.Count, Is.EqualTo(count));
        Assert.That(actual.Capacity, Is.EqualTo(count + 1));
    }

    private static long Exercise(OrderedArrayMap<int, int> map, int count)
    {
        long sum = 0;
        for (int pass = 0; pass < 128; pass++)
        {
            foreach (int value in map.Values)
                sum += value;
            foreach (var pair in map)
                sum += pair.Key + pair.Value;
            if (count == 0)
                continue;
            int key = 2 * (pass % count);
            if (!map.Remove(key, out int valueAtKey))
                throw new InvalidOperationException();
            map.Add(key + 1, valueAtKey);
            if (!map.TryGetValue(key + 1, out int moved))
                throw new InvalidOperationException();
            map.Remove(key + 1);
            map.Add(key, moved);
        }
        return sum;
    }
}
