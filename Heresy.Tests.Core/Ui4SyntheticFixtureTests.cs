using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;

using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Sequences;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class Ui4SyntheticFixtureTests
{
    // Exercise the real generator and persistence reader, not an independently
    // assembled JSON example. Linux CI already requires Python 3.
    [TestCase(1, 8, "sparse", false, 128)]
    [TestCase(32, 16, "dense", false, 4096)]
    [TestCase(1, 8, "dense", true, 256)]
    public void GeneratedFixtureLoadsWithDeclaredAuthoredAndProjectedDimensions(
        int repeats, int width, string density, bool prefixGhost, int projectedRows)
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Linux Python fixture tooling qualification.");
        DirectoryInfo? repo = new(TestContext.CurrentContext.TestDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "tools", "ui4_fixture.py")))
            repo = repo.Parent;
        if (repo is null) Assert.Ignore("Generator source checkout not present.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-ui4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "fixture.hm.json");
            ProcessStartInfo start = new("python3") { UseShellExecute = false };
            foreach (string argument in new[] { Path.Combine(repo!.FullName, "tools", "ui4_fixture.py"),
                path, "--repeats", repeats.ToString(), "--width", width.ToString(), "--density", density })
                start.ArgumentList.Add(argument);
            if (prefixGhost) start.ArgumentList.Add("--prefix-ghost");
            Process? launched;
            try { launched = Process.Start(start); }
            catch (Win32Exception)
            {
                Assert.Ignore("Python 3 is unavailable on this Linux host.");
                return;
            }
            using var process = launched!;
            if (!process.WaitForExit(10000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                Assert.Fail("Fixture generator exceeded its finite test budget.");
            }
            Assert.That(process.ExitCode, Is.Zero);
            SongDocument song = SongDocumentJson.Load(path);
            var synth = (FmSynthDefinition)song.Objects[(ObjectId)1U];
            var a = (DataPatternDefinition)song.Objects[(ObjectId)2U];
            var root = (DataSequenceDefinition)song.Objects[song.RootSequenceId];
            Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(a.RowCount, Is.EqualTo(128));
            Assert.That(a.ChannelCount, Is.EqualTo(width));
            Assert.That(root.Entries, Has.Count.EqualTo(prefixGhost ? 3 : repeats));
            Assert.That(root.Entries.Sum(e =>
                ((DataPatternDefinition)song.Objects[e.PatternId]).RowCount - e.StartRow),
                Is.EqualTo(projectedRows));
            var authored = a.Grid.EnumerateNonEmptyCells().ToArray();
            Assert.That(authored, Has.Length.EqualTo(density == "dense" ? 128 * width : 128));
            Assert.That(authored.All(c => c.Cell.Note is StartPatternNote
                && c.Cell.Effects.Count == (density == "dense" ? 1 : 0)), Is.True);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
