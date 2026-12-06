using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Heresy.Render.Playback;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class OrderedArrayMapProfileTests
{
    // Opt-in diagnostics, not host-dependent timing assertions.
    [Test]
    [Explicit("Collection throughput profile; run with a fully qualified filter.")]
    public void CompareTraversalAndMutation()
    {
        foreach (int count in new[] { 0, 8, 32, 64, 128, 256, 1024, 4096 })
        {
            var tree = new SortedDictionary<int, int>();
            var list = new SortedList<int, int>(count + 1);
            var flat = new OrderedArrayMap<int, int>(count + 1);
            for (int i = 0; i < count; i++)
            {
                tree.Add(2 * i, i);
                list.Add(2 * i, i);
                flat.Add(2 * i, i);
            }
            // Same operation sequence for each representation. Avoid random
            // number generation in timed code; count is fixed throughout.
            int[] positions = new int[8192];
            Random random = new(193);
            for (int i = 0; i < positions.Length; i++)
                positions[i] = count == 0 ? 0 : 2 * random.Next(count);
            int passes = Math.Max(512, 1048576 / Math.Max(1, count));
            long expected = (long)count * (count - 1) / 2 * passes;
            int mutations = count == 0 ? 0 : positions.Length;
            (string Name, Func<long> Traverse, Func<long> Mutate)[] arms =
            [
                ("SortedDictionary", () => WalkTree(tree, passes),
                    () => MutateTree(tree, positions, mutations)),
                ("SortedList", () => WalkList(list, passes),
                    () => MutateList(list, positions, mutations)),
                ("OrderedArrayMap", () => WalkFlat(flat, passes),
                    () => MutateFlat(flat, positions, mutations)),
            ];
            foreach (var arm in arms)
            {
                arm.Traverse();
                arm.Mutate();
            }
            double[] traversal = new double[5], mutation = new double[5];
            long[] traversalBytes = new long[3], mutationBytes = new long[3];
            double[,] traversalTimes = new double[3, 5], mutationTimes = new double[3, 5];
            long mutationExpected = positions.Take(mutations).Sum(k => (long)k / 2);
            for (int round = 0; round < 5; round++)
            {
                for (int order = 0; order < arms.Length; order++)
                {
                    int i = (round + order) % arms.Length;
                    var arm = arms[i];
                    traversalTimes[i, round] = Measure(arm.Traverse, expected, out long a);
                    mutationTimes[i, round] = Measure(arm.Mutate, mutationExpected, out long b);
                    traversalBytes[i] = Math.Max(traversalBytes[i], a);
                    mutationBytes[i] = Math.Max(mutationBytes[i], b);
                }
            }
            for (int i = 0; i < arms.Length; i++)
            {
                for (int round = 0; round < 5; round++)
                {
                    traversal[round] = traversalTimes[i, round];
                    mutation[round] = mutationTimes[i, round];
                }
                Array.Sort(traversal);
                Array.Sort(mutation);
                TestContext.Progress.WriteLine(
                    $"Ordered map: count={count}, {arms[i].Name}, " +
                    $"traversal ns/pass={traversal[2] / passes:F1}, bytes/pass={(double)traversalBytes[i] / passes:F1}, " +
                    $"mutation ns/roundtrip={(mutations == 0 ? 0 : mutation[2] / mutations):F1}, " +
                    $"mutation bytes/roundtrip={(mutations == 0 ? 0 : (double)mutationBytes[i] / mutations):F1}");
            }
        }
    }

    private static double Measure(Func<long> action, long expected, out long bytes)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        long sum = action();
        long end = Stopwatch.GetTimestamp();
        bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(expected));
        return Stopwatch.GetElapsedTime(start, end).TotalNanoseconds;
    }

    private static long WalkTree(SortedDictionary<int, int> map, int passes)
    {
        long sum = 0;
        for (int pass = 0; pass < passes; pass++)
            foreach (int value in map.Values)
                sum += value;
        return sum;
    }

    private static long WalkList(SortedList<int, int> map, int passes)
    {
        long sum = 0;
        var values = map.Values;
        for (int pass = 0; pass < passes; pass++)
            for (int i = 0; i < values.Count; i++)
                sum += values[i];
        return sum;
    }

    private static long WalkFlat(OrderedArrayMap<int, int> map, int passes)
    {
        long sum = 0;
        for (int pass = 0; pass < passes; pass++)
            foreach (int value in map.Values)
                sum += value;
        return sum;
    }

    private static long MutateTree(SortedDictionary<int, int> map, int[] positions, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            int key = positions[i], value = map[key];
            map.Remove(key);
            map.Add(key + 1, value);
            sum += map[key + 1];
            map.Remove(key + 1);
            map.Add(key, value);
        }
        return sum;
    }

    private static long MutateList(SortedList<int, int> map, int[] positions, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            int key = positions[i], value = map[key];
            map.Remove(key);
            map.Add(key + 1, value);
            sum += map[key + 1];
            map.Remove(key + 1);
            map.Add(key, value);
        }
        return sum;
    }

    private static long MutateFlat(OrderedArrayMap<int, int> map, int[] positions, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            int key = positions[i], value = map[key];
            map.Remove(key);
            map.Add(key + 1, value);
            sum += map[key + 1];
            map.Remove(key + 1);
            map.Add(key, value);
        }
        return sum;
    }
}
