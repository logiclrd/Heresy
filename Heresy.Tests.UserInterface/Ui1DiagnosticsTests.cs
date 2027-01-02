using System;
using System.Linq;
using System.Threading.Tasks;

using Heresy.UserInterface.Diagnostics;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class Ui1DiagnosticsTests
{
    [TestCase(null, 32768, 180)]
    [TestCase("", 32768, 180)]
    [TestCase("0", 32768, 180)]
    [TestCase("1", 262144, 600)]
    public void CaptureProfilesAreExplicitAndBounded(string? value, int capacity, int seconds)
        => Assert.That(Ui1Diagnostics.CaptureLimits(value), Is.EqualTo((capacity, seconds)));

    [TestCase("2")]
    [TestCase("600")]
    public void InvalidCaptureProfileIsRejected(string value)
        => Assert.Throws<ArgumentException>(() => Ui1Diagnostics.CaptureLimits(value));

    [Test]
    public void JournalIsBoundedAndNeverOverwritesCommittedRecords()
    {
        var journal = new Ui1Diagnostics.Journal(2);
        var first = new Ui1Diagnostics.Entry(10, 1,
            Ui1Diagnostics.EventKind.PositionPost, journal.NextId(), 3, 7);
        var second = new Ui1Diagnostics.Entry(20, 2,
            Ui1Diagnostics.EventKind.PositionBegin, first.Id);
        Assert.That(journal.TryRead(0, out _), Is.False);
        journal.Append(first);
        journal.Append(second);
        journal.Append(new Ui1Diagnostics.Entry(30, 2,
            Ui1Diagnostics.EventKind.PositionEnd, first.Id));
        Assert.Multiple(() =>
        {
            Assert.That(journal.Reserved, Is.EqualTo(3));
            Assert.That(journal.Dropped, Is.EqualTo(1));
            Assert.That(journal.TryRead(0, out var actual), Is.True);
            Assert.That(actual, Is.EqualTo(first));
            Assert.That(journal.TryRead(1, out actual), Is.True);
            Assert.That(actual, Is.EqualTo(second));
            Assert.That(journal.TryRead(2, out _), Is.False);
            Assert.That(journal.NextId(), Is.EqualTo(first.Id + 1));
        });
    }

    [Test]
    public void ConcurrentWritersReserveDistinctCompleteSlots()
    {
        const int count = 1024;
        var journal = new Ui1Diagnostics.Journal(count);
        Parallel.For(0, count, value =>
        {
            long id = journal.NextId();
            journal.Append(new Ui1Diagnostics.Entry(value, value,
                Ui1Diagnostics.EventKind.PositionPost, id, value * 2L));
        });
        var entries = Enumerable.Range(0, count).Select(index =>
        {
            Assert.That(journal.TryRead(index, out var entry), Is.True);
            return entry;
        }).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(journal.Reserved, Is.EqualTo(count));
            Assert.That(journal.Dropped, Is.Zero);
            Assert.That(entries.Select(e => e.Id).Distinct().Count(), Is.EqualTo(count));
            Assert.That(entries.Select(e => e.Thread).Distinct().Count(), Is.EqualTo(count));
            Assert.That(entries.All(e => e.A == e.Ticks * 2 && e.Thread == e.Ticks), Is.True);
        });
    }
}
