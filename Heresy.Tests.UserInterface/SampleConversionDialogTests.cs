using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleConversionDialogTests
{
	private static SampleConversionOption Option(SampleConversionEncoding encoding) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Encoding == encoding);

	private static SampleDefinition Add(SongDocument doc)
	{
		var pcm = new SamplePcmData(8000, 1, [0.1234567f, -0.5f, 0.25f]);
		var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(pcm));
		doc.Add(sample);
		return sample;
	}

	private static ListBoxItem Row(SampleConversionDialog dialog, SampleConversionOption option) =>
		dialog._options.Items.Cast<ListBoxItem>().Single(item => Equals(item.DataContext, option));

	private static string? BitrateText(SampleConversionDialog dialog, SampleConversionOption option) =>
		((TextBlock)((Grid)Row(dialog, option).Content!).Children[1]).Text;

	private static string ActualText(SampleConversionCandidate candidate) =>
		(candidate.ActualBitrate / 1000.0).ToString("N1", CultureInfo.CurrentCulture) + " actual";

	private static void CheckRateOrder(IEnumerable<double?> values, bool ascending)
	{
		var rates = values.ToArray();
		var knownFirst = rates.OrderBy(v => !v.HasValue);
		Assert.That(rates, Is.EqualTo(ascending ? knownFirst.ThenBy(v => v).ToArray()
			: knownFirst.ThenByDescending(v => v).ToArray()));
	}

	private static SampleConversionOption Cbr(int kbps) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Encoding == SampleConversionEncoding.Mp3Cbr && o.TargetBitrateKbps == kbps);

	private static async Task WaitFor(Func<bool> condition)
	{
		var limit = DateTime.UtcNow.AddSeconds(10);
		while (!condition())
		{
			if (DateTime.UtcNow >= limit) Assert.Fail("Timed out awaiting dialog state.");
			await Task.Delay(10);
		}
	}

	[AvaloniaTest]
	public async Task ModeFilterPreservesMeasurementsAndSharedSelectionAndRestoresOriginalVoices()
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var original = source.Pcm;
		List<LivePlaybackEvent> events = [];
		int preparations = 0;
		var dialog = new SampleConversionDialog(sample, source, new PatternLiveAuditionActions(e =>
		{
			events.Add(e);
			return Task.CompletedTask;
		}), null, (s, option, token, progress) =>
		{
			Interlocked.Increment(ref preparations);
			return SampleAudioCodec.PrepareConversion(s, option, token, progress);
		});
		dialog.Show();
		try
		{
			SampleConversionOption[] Rows() => dialog._options.Items.Cast<ListBoxItem>()
				.Select(item => (SampleConversionOption)item.DataContext!).ToArray();
			var shared = Rows().Where(o => o.BitrateMode is null).ToArray();
			Assert.That(dialog._bitrateMode.SelectedIndex, Is.Zero);
			Assert.That(dialog._group.IsChecked, Is.True);
			Assert.That(Rows().Count(o => o.Container == SampleConversionContainer.Mp3), Is.EqualTo(10));
			Assert.That(Rows().Count(o => o.Container == SampleConversionContainer.OggVorbis), Is.EqualTo(11));
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(1, 0, 1, true));
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(2, 7, 1.5, true));
			var originalSound = ((StartSamplePreviewCommand)events[0].Commands.Single()).Sound;
			uint[] ids = events.Select(e => e.Target.VirtualChannelId).ToArray();
			events.Clear();

			dialog._bitrateMode.SelectedIndex = 1;
			Assert.That(dialog._options.SelectedItem, Is.Null);
			Assert.That(Rows().Where(o => o.BitrateMode is null), Is.EquivalentTo(shared));
			Assert.That(Rows().Where(o => o.BitrateMode is not null).Select(o => o.TargetBitrateKbps),
				Is.EqualTo(new int?[] { 24, 32, 40, 48, 56, 64 }));
			Assert.That(preparations, Is.Zero);
			foreach (var row in Rows().Where(o => o.BitrateMode == SampleConversionBitrateMode.Cbr))
				Assert.That(BitrateText(dialog, row), Does.EndWith(" nominal"));
			var target = Cbr(32);
			var before = Rows();
			dialog._options.SelectedItem = Row(dialog, target);
			await WaitFor(() => dialog.CurrentCandidate?.Option == target);
			var candidate = dialog.CurrentCandidate!;
			Assert.That(dialog._ok.IsEnabled, Is.True);
			string rate = BitrateText(dialog, target)!;
			Assert.That(rate, Is.EqualTo(ActualText(candidate)));
			Assert.That(Rows(), Is.EqualTo(before));
			Assert.That(((ReplaceSamplePreviewPcmCommand)events.Single().Commands.Single()).VoiceIds, Is.EqualTo(ids));
			events.Clear();

			// Hidden ready row: restore original without a new note/candidate.
			dialog._bitrateMode.SelectedIndex = 0;
			await WaitFor(() => dialog.CurrentCandidate is null && !dialog._ok.IsEnabled);
			Assert.That(dialog.CurrentCandidate, Is.Null);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			Assert.That(dialog._options.SelectedItem, Is.Null);
			Assert.That(() => sample.CreateConversionPreview(candidate), Throws.TypeOf<ObjectDisposedException>());
			var restore = (ReplaceSamplePreviewPcmCommand)events.Single().Commands.Single();
			Assert.That(restore.Sound, Is.SameAs(originalSound));
			Assert.That(restore.VoiceIds, Is.EqualTo(ids));
			events.Clear();

			// Choose an MP3 VBR row and switch the other way. Measurements
			// remain per-setting even after candidate disposal.
			var vbr = Option(SampleConversionEncoding.Mp3V2);
			dialog._options.SelectedItem = Row(dialog, vbr);
			await WaitFor(() => dialog.CurrentCandidate?.Option == vbr);
			string vbrRate = BitrateText(dialog, vbr)!;
			dialog._bitrateMode.SelectedIndex = 1;
			await WaitFor(() => dialog.CurrentCandidate is null && !dialog._ok.IsEnabled);
			Assert.That(dialog._options.SelectedItem, Is.Null);
			Assert.That(BitrateText(dialog, target), Is.EqualTo(rate));
			Assert.That(preparations, Is.EqualTo(2));
			// Explicit sort after measurement uses actual (not nominal) rate.
			double? Rate(SampleConversionOption o) => o == target ? candidate.ActualBitrate : o.InitialBitrate(source.Pcm)?.BitsPerSecond;
			foreach (bool group in new[] { true, false })
			{
				dialog._group.IsChecked = group;
				for (int sort = 0; sort < 2; sort++)
				{
					if (group)
						foreach (var family in Rows().GroupBy(o => o.Container == SampleConversionContainer.Aifc ? SampleConversionContainer.Aiff : o.Container))
							CheckRateOrder(family.Select(Rate), sort == 0);
					else CheckRateOrder(Rows().Select(Rate), sort == 0);
					dialog._bitrateHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				}
			}
			var wave = Option(SampleConversionEncoding.WavePcm16);
			dialog._options.SelectedItem = Row(dialog, wave);
			await WaitFor(() => dialog.CurrentCandidate?.Option == wave);
			var sharedCandidate = dialog.CurrentCandidate;
			events.Clear();
			dialog._bitrateMode.SelectedIndex = 0;
			Assert.That(BitrateText(dialog, vbr), Is.EqualTo(vbrRate));
			Assert.That(dialog.CurrentCandidate, Is.SameAs(sharedCandidate));
			Assert.That(dialog._ok.IsEnabled, Is.True);
			Assert.That(dialog._piano.IsEnabled, Is.True);
			Assert.That(dialog._options.SelectedItem, Is.SameAs(Row(dialog, wave)));
			dialog._bitrateMode.SelectedIndex = 1;
			Assert.That(dialog.CurrentCandidate, Is.SameAs(sharedCandidate));
			Assert.That(events, Is.Empty);
			Assert.That(preparations, Is.EqualTo(3));
			Assert.That(sample.PcmData, Is.SameAs(original));

			// The selector does not get the tracker audition shortcuts.
			dialog._bitrateMode.Focus();
			Assert.That(dialog._bitrateMode.IsFocused, Is.True);
			dialog._bitrateMode.RaiseEvent(new KeyEventArgs
			{
				RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, PhysicalKey = PhysicalKey.Z,
			});
			Assert.That(events, Is.Empty);
			dialog._bitrateMode.RaiseEvent(new KeyEventArgs
			{
				RoutedEvent = InputElement.KeyDownEvent, Key = Key.F8, PhysicalKey = PhysicalKey.F8,
			});
			await WaitFor(() => events.Count > 0);
			Assert.That(events.SelectMany(e => e.Commands), Is.All.TypeOf<NoteCutCommand>());
		}
		finally
		{
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	[TestCase(SampleConversionEncoding.WavePcm8)]
	[TestCase(SampleConversionEncoding.Mp3V2)]
	[TestCase(SampleConversionEncoding.Mp3Cbr)]
	public async Task ModeSwitchWhileEncodingKeepsSharedGenerationButSupersedesHiddenLossy(SampleConversionEncoding encoding)
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var first = encoding == SampleConversionEncoding.Mp3Cbr ? Cbr(32) : Option(encoding);
		var next = Option(SampleConversionEncoding.FlacPcm16);
		var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
		var completed = new TaskCompletionSource<SampleConversionCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var gate = new ManualResetEventSlim(false);
		int preparations = 0;
		var dialog = new SampleConversionDialog(sample, source, null, null, (s, target, ct, progress) =>
		{
			Interlocked.Increment(ref preparations);
			if (target != first) return SampleAudioCodec.PrepareConversion(s, target, ct, progress);
			started.SetResult(ct);
			if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
			// Deliberately ignore cancellation after the gate to stress the
			// generation check rather than just cooperative cancellation.
			var candidate = SampleAudioCodec.PrepareConversion(s, target);
			completed.SetResult(candidate);
			return candidate;
		});
		dialog.Show();
		try
		{
			int startingMode = encoding == SampleConversionEncoding.Mp3Cbr ? 1 : 0;
			dialog._bitrateMode.SelectedIndex = startingMode;
			dialog._options.SelectedItem = Row(dialog, first);
			CancellationToken token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
			Assert.That(dialog._piano.IsEnabled, Is.True);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			dialog._bitrateMode.SelectedIndex = 1 - startingMode;
			if (first.BitrateMode is null)
			{
				Assert.That(token.IsCancellationRequested, Is.False);
				Assert.That(dialog._options.SelectedItem, Is.SameAs(Row(dialog, first)));
				Assert.That(dialog._piano.IsEnabled, Is.True);
				dialog._bitrateMode.SelectedIndex = startingMode;
				Assert.That(preparations, Is.EqualTo(1));
				gate.Set();
				await WaitFor(() => dialog.CurrentCandidate?.Option == first);
				Assert.That(dialog.CurrentCandidate, Is.SameAs(await completed.Task));
				Assert.That(dialog._ok.IsEnabled, Is.True);
			}
			else
			{
				Assert.That(token.IsCancellationRequested, Is.True);
				Assert.That(dialog._options.SelectedItem, Is.Null);
				await WaitFor(() => dialog.CurrentCandidate is null && !dialog._ok.IsEnabled);
				Assert.That(dialog._ok.IsEnabled, Is.False);
				dialog._bitrateMode.SelectedIndex = startingMode;
				Assert.That(dialog._options.SelectedItem, Is.Null);
				dialog._options.SelectedItem = Row(dialog, next);
				await WaitFor(() => dialog.CurrentCandidate?.Option == next);
				var current = dialog.CurrentCandidate;
				dialog._bitrateMode.SelectedIndex = 1 - startingMode;
				gate.Set();
				var obsolete = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
				await WaitFor(() =>
				{
					try { sample.CreateConversionPreview(obsolete); return false; }
					catch (ObjectDisposedException) { return true; }
				});
				Assert.That(dialog.CurrentCandidate, Is.SameAs(current));
				Assert.That(dialog._ok.IsEnabled, Is.True);
				dialog._bitrateMode.SelectedIndex = startingMode;
				Assert.That(BitrateText(dialog, first), Is.EqualTo(encoding == SampleConversionEncoding.Mp3Cbr
					? (32.0).ToString("N1", CultureInfo.CurrentCulture) + " nominal" : "Unknown"));
				Assert.That(preparations, Is.EqualTo(2));
			}
		}
		finally
		{
			gate.Set();
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task EstimatedAndNominalBitratesBecomeActualInPlaceAndExplicitSortUsesMeasurements()
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var dialog = new SampleConversionDialog(sample, source, null, null);
		dialog.Show();
		try
		{
			ListBoxItem[] Items() => dialog._options.Items.Cast<ListBoxItem>().ToArray();
			SampleConversionOption[] Rows() => Items().Select(item => (SampleConversionOption)item.DataContext!).ToArray();
			var flac = Option(SampleConversionEncoding.FlacPcm16);
			var wave = Option(SampleConversionEncoding.WavePcm16);
			Assert.That(BitrateText(dialog, flac), Does.EndWith(" est."));
			Assert.That(BitrateText(dialog, wave), Does.EndWith(" nominal"));
			dialog._group.IsChecked = false;
			CheckRateOrder(Rows().Select(o => o.InitialBitrate(source.Pcm)?.BitsPerSecond), true);
			Assert.That(Array.IndexOf(Rows(), flac), Is.LessThan(Array.IndexOf(Rows(), wave)));
			dialog._bitrateHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			CheckRateOrder(Rows().Select(o => o.InitialBitrate(source.Pcm)?.BitsPerSecond), false);
			var startingItems = Items();
			dialog._options.SelectedItem = Row(dialog, flac);
			await dialog.SelectAsync(flac);
			var flacCandidate = dialog.CurrentCandidate!;
			Assert.That(BitrateText(dialog, flac), Is.EqualTo(ActualText(flacCandidate)));
			Assert.That(Items(), Is.EqualTo(startingItems), "completion updates text, not list items");
			var flacRate = flacCandidate.ActualBitrate;
			var flacText = BitrateText(dialog, flac);
			// The source is deliberately only three frames; container overhead
			// makes actual rates dramatically different from preflight rates.
			Assert.That(flacRate, Is.GreaterThan(flac.InitialBitrate(source.Pcm)!.Value.BitsPerSecond));
			dialog._options.SelectedItem = Row(dialog, wave);
			await dialog.SelectAsync(wave);
			var waveCandidate = dialog.CurrentCandidate!;
			Assert.That(BitrateText(dialog, wave), Is.EqualTo(ActualText(waveCandidate)));
			Assert.That(BitrateText(dialog, flac), Is.EqualTo(flacText), "retain only the previous measurement");
			Assert.That(Items(), Is.EqualTo(startingItems));
			dialog._bitrateHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			CheckRateOrder(Rows().Select(o => o == flac ? flacRate
				: o == wave ? waveCandidate.ActualBitrate
				: o.InitialBitrate(source.Pcm)?.BitsPerSecond), true);
			Assert.That(dialog.CurrentCandidate, Is.SameAs(waveCandidate));
			Assert.That(((ListBoxItem)dialog._options.SelectedItem!).DataContext, Is.EqualTo(wave));
			Assert.That(BitrateText(dialog, flac), Is.EqualTo(flacText));
			Assert.That(BitrateText(dialog, wave), Is.EqualTo(ActualText(waveCandidate)));
		}
		finally
		{
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task AiffOptionsDisplayNominalThenActualRatesWithoutMovingRows()
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var dialog = new SampleConversionDialog(sample, source, null, null);
		dialog.Show();
		try
		{
			var aiff = SampleAudioCodec.ConversionOptions.Where(o =>
				o.Container is SampleConversionContainer.Aiff or SampleConversionContainer.Aifc).ToArray();
			Assert.That(aiff.Length, Is.EqualTo(5));
			var rows = dialog._options.Items.Cast<ListBoxItem>().ToArray();
			var measured = new Dictionary<SampleConversionOption, string>();
			foreach (var option in aiff)
			{
				Assert.That(BitrateText(dialog, option), Does.EndWith(" nominal"));
				await dialog.SelectAsync(option);
				Assert.That(dialog.CurrentCandidate, Is.Not.Null);
				Assert.That(dialog.CurrentCandidate!.Option, Is.EqualTo(option));
				Assert.That(dialog._ok.IsEnabled, Is.True);
				measured.Add(option, ActualText(dialog.CurrentCandidate!));
				Assert.That(dialog._options.Items.Cast<ListBoxItem>().ToArray(), Is.EqualTo(rows));
			}
			foreach (var entry in measured)
				Assert.That(BitrateText(dialog, entry.Key), Is.EqualTo(entry.Value));
		}
		finally
		{
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task VorbisUnknownHigherRateBecomesActualWithoutMovingRows()
	{
		var doc = new SongDocument();
		var pcm = new SamplePcmData(96000, 1, Enumerable.Range(0, 16017)
			.Select(i => 0.3f * MathF.Sin(i * 0.03f)).ToArray());
		var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(pcm));
		doc.Add(sample);
		var source = SampleHistoryPayload.Capture(sample);
		var dialog = new SampleConversionDialog(sample, source, null, null);
		dialog.Show();
		try
		{
			var option = Option(SampleConversionEncoding.VorbisQ4);
			var options = SampleAudioCodec.ConversionOptions.Where(o => o.Container == SampleConversionContainer.OggVorbis).ToArray();
			ListBoxItem[] Rows() => dialog._options.Items.Cast<ListBoxItem>().ToArray();
			Assert.That(options.Select(o => BitrateText(dialog, o)), Is.All.EqualTo("Unknown"));
			Assert.That(dialog._group.IsChecked, Is.True);
			var grouped = Rows().Select(r => (SampleConversionOption)r.DataContext!).ToArray();
			int firstVorbis = Array.IndexOf(grouped, options[0]);
			Assert.That(firstVorbis, Is.GreaterThan(0));
			Assert.That(grouped.Skip(firstVorbis).Take(options.Length), Is.EqualTo(options));
			Assert.That(grouped[firstVorbis + options.Length].Container, Is.EqualTo(SampleConversionContainer.Wave));
			dialog._group.IsChecked = false;
			Assert.That(Rows().TakeLast(options.Length).Select(r => (SampleConversionOption)r.DataContext!), Is.EqualTo(options));
			dialog._bitrateHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(Rows().TakeLast(options.Length).Select(r => (SampleConversionOption)r.DataContext!), Is.EqualTo(options));
			var before = Rows();
			await dialog.SelectAsync(option);
			Assert.That(dialog.CurrentCandidate, Is.Not.Null);
			Assert.That(BitrateText(dialog, option), Is.EqualTo(ActualText(dialog.CurrentCandidate!)));
			Assert.That(Rows(), Is.EqualTo(before));
			dialog._group.IsChecked = true;
			var group = Rows().Select(r => (SampleConversionOption)r.DataContext!)
				.Where(o => o.Container == SampleConversionContainer.OggVorbis).ToArray();
			Assert.That(group[0], Is.EqualTo(option), "known measurements precede unknown rates within a group");
		}
		finally
		{
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task Mp3OptionsRespectSourceConstraintsAndRecordActualRatesInPlace()
	{
		var doc = new SongDocument();
		var pcm = new SamplePcmData(44100, 2, Enumerable.Range(0, 32034)
			.Select(i => 0.25f * MathF.Sin(i * 0.037f)).ToArray());
		var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(pcm));
		doc.Add(sample);
		var dialog = new SampleConversionDialog(sample, SampleHistoryPayload.Capture(sample), null, null);
		dialog.Show();
		try
		{
			var mp3 = SampleAudioCodec.ConversionOptions.Where(o => o.Container == SampleConversionContainer.Mp3
				&& o.BitrateMode == SampleConversionBitrateMode.Vbr).ToArray();
			Assert.That(mp3.Length, Is.EqualTo(10));
			foreach (var row in mp3) Assert.That(BitrateText(dialog, row), Does.EndWith(" est."));
			var rows = dialog._options.Items.Cast<ListBoxItem>().ToArray();
			var option = Option(SampleConversionEncoding.Mp3V2);
			await dialog.SelectAsync(option);
			Assert.That(dialog.CurrentCandidate, Is.Not.Null);
			Assert.That(dialog._ok.IsEnabled, Is.True);
			Assert.That(BitrateText(dialog, option), Is.EqualTo(ActualText(dialog.CurrentCandidate!)));
			Assert.That(dialog._options.Items.Cast<ListBoxItem>().ToArray(), Is.EqualTo(rows));
		}
		finally
		{
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task GroupSortKeepsFamiliesAscendingAndPreservesSelectionAndMeasurements()
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var dialog = new SampleConversionDialog(sample, source, null, null);
		dialog.Show();
		try
		{
			SampleConversionOption[] Rows() => dialog._options.Items.Cast<ListBoxItem>()
				.Select(item => (SampleConversionOption)item.DataContext!).ToArray();
			string Family(SampleConversionOption option) => option.Container switch
			{
				SampleConversionContainer.Aiff or SampleConversionContainer.Aifc => "AIFF",
				_ => option.Container.ToString().ToUpperInvariant(),
			};
			var wave8 = Option(SampleConversionEncoding.WavePcm8);
			var measured = new Dictionary<SampleConversionOption, double>();
			double? Rate(SampleConversionOption option) => measured.TryGetValue(option, out var rate)
				? rate : option.InitialBitrate(source.Pcm)?.BitsPerSecond;
			void CheckRates(IEnumerable<SampleConversionOption> options, bool ascending)
				=> CheckRateOrder(options.Select(Rate), ascending);
			void CheckGroups(bool ascending)
			{
				var rows = Rows();
				var families = rows.Select(Family).ToArray();
				Assert.That(families, Is.EqualTo(families.OrderBy(f => f, StringComparer.Ordinal).ToArray()));
				Assert.That(rows.Count(o => Family(o) == "AIFF"), Is.EqualTo(5));
				foreach (var group in rows.GroupBy(Family))
					CheckRates(group, ascending);
			}

			Assert.That(dialog._group.IsChecked, Is.True);
			CheckGroups(true);
			dialog._group.IsChecked = false;
			CheckRates(Rows(), true);
			dialog._group.IsChecked = true;
			CheckGroups(true);
			dialog._bitrateHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			CheckGroups(false);
			// Prepare a setting whose measured rate differs substantially from
			// its nominal rate. Completion still must not move the row.
			var before = Rows();
			dialog._options.SelectedItem = Row(dialog, wave8);
			await dialog.SelectAsync(wave8);
			var candidate = dialog.CurrentCandidate!;
			Assert.That(candidate.ActualBitrate, Is.GreaterThan(wave8.InitialBitrate(source.Pcm)!.Value.BitsPerSecond));
			measured.Add(wave8, candidate.ActualBitrate);
			Assert.That(Rows(), Is.EqualTo(before));
			string actual = ActualText(candidate);

			void CheckSelection()
			{
				Assert.That(dialog.CurrentCandidate, Is.SameAs(candidate));
				Assert.That(dialog._options.SelectedItem, Is.SameAs(Row(dialog, wave8)));
				Assert.That(BitrateText(dialog, wave8), Is.EqualTo(actual));
				Assert.That(dialog._ok.IsEnabled, Is.True);
			}
			dialog._group.IsChecked = false;
			CheckRates(Rows(), false);
			CheckSelection();
			dialog._group.IsChecked = true;
			CheckGroups(false);
			CheckSelection();
			dialog._bitrateHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			CheckGroups(true);
			CheckSelection();
			dialog._group.IsChecked = false;
			CheckRates(Rows(), true);
			CheckSelection();
		}
		finally
		{
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task LateOrFailedCandidateCannotReplaceCurrentSelection()
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var first = Option(SampleConversionEncoding.WavePcm8);
		var second = Option(SampleConversionEncoding.WaveFloat32);
		var fail = Option(SampleConversionEncoding.WavePcm24);
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var gate = new ManualResetEventSlim(false);
		SampleConversionCandidate? late = null;
		var dialog = new SampleConversionDialog(sample, source, null, null, (s, option, ct, progress) =>
		{
			if (option == first)
			{
				started.SetResult();
				if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
				// Simulate an encoder that finishes despite cancellation.
				return late = SampleAudioCodec.PrepareConversion(s, option);
			}
			if (option == fail) throw new InvalidOperationException("Test encoder failure.");
			return SampleAudioCodec.PrepareConversion(s, option, ct, progress);
		});
		dialog.Show();
		Task old = dialog.SelectAsync(first);
		try
		{
			await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
			Assert.That(dialog._ok.IsEnabled, Is.False);
			await dialog.SelectAsync(second);
			Assert.That(dialog.CurrentCandidate!.Option, Is.EqualTo(second));
			Assert.That(dialog._ok.IsEnabled, Is.True);
			gate.Set();
			await old;
			Assert.That(dialog.CurrentCandidate!.Option, Is.EqualTo(second));
			Assert.That(() => sample.CreateConversionPreview(late!), Throws.TypeOf<ObjectDisposedException>());
			Assert.That(BitrateText(dialog, first), Does.EndWith(" nominal"), "late candidate must not publish a measurement");
			Assert.That(BitrateText(dialog, second), Is.EqualTo(ActualText(dialog.CurrentCandidate!)));
			var qualified = dialog.CurrentCandidate;
			await dialog.SelectAsync(fail);
			Assert.That(dialog.CurrentCandidate, Is.Null);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			Assert.That(() => sample.CreateConversionPreview(qualified!), Throws.TypeOf<ObjectDisposedException>());
			Assert.That(BitrateText(dialog, fail), Does.EndWith(" nominal"), "failed candidate must not publish a measurement");
			Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
		}
		finally
		{
			gate.Set();
			await old;
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task OriginalAuditionStartsWithoutConversionAndSurvivesFirstSelection()
	{
		var sample = Add(new SongDocument());
		sample.Region = new SampleRegion(1, 3);
		sample.Loop = new SampleLoop(SampleLoopMode.PingPong, 1, 3);
		var source = SampleHistoryPayload.Capture(sample);
		var option = Option(SampleConversionEncoding.WavePcm8);
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var gate = new ManualResetEventSlim(false);
		int preparations = 0;
		List<LivePlaybackEvent> events = [];
		var dialog = new SampleConversionDialog(sample, source, new PatternLiveAuditionActions(e =>
		{
			events.Add(e);
			return Task.CompletedTask;
		}), null, (s, target, ct, progress) =>
		{
			Interlocked.Increment(ref preparations);
			started.SetResult();
			if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
			return SampleAudioCodec.PrepareConversion(s, target, ct, progress);
		});
		dialog.Show();
		Task pending = Task.CompletedTask;
		try
		{
			Assert.That(dialog._options.SelectedItem, Is.Null);
			Assert.That(dialog._piano.IsEnabled, Is.True);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			Assert.That(dialog.CurrentCandidate, Is.Null);
			// Hold, release and F8 all work before any target is selected.
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(1, 0, 1, false));
			var original = ((StartSamplePreviewCommand)events.Single().Commands.Single()).Sound;
			Assert.That(original.SourceId, Is.EqualTo(sample.Id));
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOff(1));
			Assert.That(events[1].Commands.Single(), Is.TypeOf<NoteOffCommand>());
			await dialog.HandleAuditionAsync(new PianoPreviewStopAll());
			Assert.That(events[2].Commands.Single(), Is.TypeOf<NoteCutCommand>());
			events.Clear();
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(2, 0, 1, true));
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(3, 7, 1.5, true));
			Assert.That(events.Count, Is.EqualTo(2));
			Assert.That(events.Select(e => ((StartSamplePreviewCommand)e.Commands.Single()).Sound),
				Is.All.SameAs(original));
			uint[] voiceIds = events.Select(e => e.Target.VirtualChannelId).ToArray();
			Assert.That(preparations, Is.Zero, "opening and auditioning must not encode anything");
			events.Clear();

			pending = dialog.SelectAsync(option);
			await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
			Assert.That(dialog._piano.IsEnabled, Is.True);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(4, 12, 2, true));
			Assert.That(events.Count, Is.EqualTo(1), "new notes start on retained original PCM");
			Assert.That(((StartSamplePreviewCommand)events[0].Commands.Single()).Sound, Is.SameAs(original));
			voiceIds = [..voiceIds, events[0].Target.VirtualChannelId];
			events.Clear();
			gate.Set();
			await pending;
			Assert.That(dialog.CurrentCandidate!.Option, Is.EqualTo(option));
			Assert.That(dialog._piano.IsEnabled, Is.True);
			Assert.That(dialog._ok.IsEnabled, Is.True);
			var replace = (ReplaceSamplePreviewPcmCommand)events.Single().Commands.Single();
			Assert.That(replace.VoiceIds, Is.EqualTo(voiceIds));
			Assert.That(replace.Sound, Is.Not.SameAs(original));
			Assert.That(preparations, Is.EqualTo(1));

			// Returning to no selection restores precisely the original sound,
			// by the same non-retriggering publication mechanism.
			events.Clear();
			await dialog.ClearSelectionAsync();
			var restore = (ReplaceSamplePreviewPcmCommand)events.Single().Commands.Single();
			Assert.That(restore.Sound, Is.SameAs(original));
			Assert.That(restore.VoiceIds, Is.EqualTo(voiceIds));
			Assert.That(dialog.CurrentCandidate, Is.Null);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			Assert.That(dialog._piano.IsEnabled, Is.True);
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(5, 12, 2, true));
			Assert.That(((StartSamplePreviewCommand)events[^1].Commands.Single()).Sound, Is.SameAs(original));
			Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
			Assert.That(sample.PendingAsset, Is.SameAs(source.Encoding));
			Assert.That(preparations, Is.EqualTo(1));
		}
		finally
		{
			gate.Set();
			await pending;
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

	[AvaloniaTest]
	public async Task ConversionRetainsLatchedVoicesAndPublishesOnlyQualifiedCurrentPcm()
	{
		var sample = Add(new SongDocument());
		var source = SampleHistoryPayload.Capture(sample);
		var first = Option(SampleConversionEncoding.WavePcm8);
		var slow = Option(SampleConversionEncoding.WavePcm16);
		var latest = Option(SampleConversionEncoding.WaveFloat32);
		var fail = Option(SampleConversionEncoding.WavePcm24);
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var gate = new ManualResetEventSlim(false);
		List<LivePlaybackEvent> events = [];
		var dialog = new SampleConversionDialog(sample, source, new PatternLiveAuditionActions(e =>
		{
			events.Add(e);
			return Task.CompletedTask;
		}), null, (s, option, ct, progress) =>
		{
			if (option == slow)
			{
				started.SetResult();
				if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
				return SampleAudioCodec.PrepareConversion(s, option); // late despite cancellation
			}
			if (option == fail) throw new InvalidOperationException("Failed encoder");
			return SampleAudioCodec.PrepareConversion(s, option, ct, progress);
		});
		dialog.Show();
		Task pending = Task.CompletedTask;
		try
		{
			await dialog.SelectAsync(first);
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(1, 0, 1, true));
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(2, 7, 1.5, true));
			Assert.That(events.Select(e => e.Commands.Single()), Is.All.TypeOf<StartSamplePreviewCommand>());
			uint[] originalIds = events.Select(e => e.Target.VirtualChannelId).ToArray();
			Assert.That(originalIds.Length, Is.EqualTo(2));
			var firstSound = ((StartSamplePreviewCommand)events[0].Commands.Single()).Sound;
			events.Clear();

			pending = dialog.SelectAsync(slow);
			await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
			Assert.That(dialog._ok.IsEnabled, Is.False);
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(3, 12, 2, true));
			Assert.That(events.Count, Is.EqualTo(1));
			Assert.That(((StartSamplePreviewCommand)events.Single().Commands.Single()).Sound, Is.SameAs(firstSound));
			originalIds = [..originalIds, events.Single().Target.VirtualChannelId];
			events.Clear();
			await dialog.SelectAsync(latest);
			Assert.That(events.Count, Is.EqualTo(1));
			Assert.That(events[0].Target, Is.EqualTo(ChannelTarget.AllVirtual));
			var replace = (ReplaceSamplePreviewPcmCommand)events[0].Commands.Single();
			Assert.That(replace.VoiceIds, Is.EqualTo(originalIds));
			Assert.That(replace.Sound, Is.Not.SameAs(firstSound));
			gate.Set();
			await pending;
			Assert.That(events.Count, Is.EqualTo(1), "the obsolete conversion cannot publish");
			await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(4, 12, 2, true));
			Assert.That(((StartSamplePreviewCommand)events[^1].Commands.Single()).Sound, Is.SameAs(replace.Sound));

			events.Clear();
			await dialog.SelectAsync(fail);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			Assert.That(events.Count, Is.EqualTo(3), "failure cuts all retained voices");
			await dialog.HandleAuditionAsync(new PianoPreviewStopAll());
			Assert.That(events.Count, Is.EqualTo(3));
			Assert.That(events.Select(e => e.Commands.Single()), Is.All.TypeOf<NoteCutCommand>());
			events.Clear();
			await dialog.SelectAsync(first);
			Assert.That(events, Is.Empty, "stopped notes cannot be revived by conversion");
		}
		finally
		{
			gate.Set();
			await pending;
			dialog.Close();
			await dialog.StopAuditionAsync();
		}
	}

    [AvaloniaTest]
    public async Task FailedPreparationLeavesSilentPlaceholdersUntilReadyAndPromotesOnlyLiveNotes()
    {
        var sample = Add(new SongDocument());
        var source = SampleHistoryPayload.Capture(sample);
        var first = Option(SampleConversionEncoding.WavePcm8);
        var fail = Option(SampleConversionEncoding.WavePcm24);
        var slow = Option(SampleConversionEncoding.WavePcm16);
        using var gate = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<LivePlaybackEvent> events = [];
        var dialog = new SampleConversionDialog(sample, source, new PatternLiveAuditionActions(e =>
        {
            events.Add(e);
            return Task.CompletedTask;
        }), null, (s, option, ct, progress) =>
        {
            if (option == fail) throw new InvalidOperationException("failed");
            if (option == slow)
            {
                entered.TrySetResult();
                if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return SampleAudioCodec.PrepareConversion(s, option, ct, progress);
        });
        dialog.Show();
        Task pending = Task.CompletedTask;
        try
        {
            await dialog.SelectAsync(first);
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(1, 0, 1, false));
            await dialog.SelectAsync(fail);
            Assert.That(events[^1].Commands.Single(), Is.TypeOf<NoteCutCommand>());
            events.Clear();
            pending = dialog.SelectAsync(slow);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // PC Hold released before readiness, PC Latch replaced by a
            // neighbour, and MIDI Hold with the same pitch as the latter.
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(2, 0, 1, false));
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOff(2));
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(3, 5, 1.3, true));
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(4, 6, 1.4, true));
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(4, 6, 1.4, false)
                { MidiChannel = 2, Level = 0.5, BendFactor = 1.2, InputTimestamp = 123 });
            await dialog.PreviewPlayback.SetMidiBendAsync(2, 0.75, 124);
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOn(5, 12, 2, false)
                { MidiChannel = 2 });
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOff(5) { IsMidi = true });
            Assert.That(events, Is.Empty);
            Assert.That(dialog.PreviewPlayback.SoundingNotes.Count, Is.EqualTo(2));
            gate.Set();
            await pending;
            Assert.That(events.Count, Is.EqualTo(2));
            var starts = events.Select(e => (StartSamplePreviewCommand)e.Commands.Single()).ToArray();
            Assert.That(starts[0].Sound, Is.SameAs(starts[1].Sound));
            Assert.That(starts[0].InitialPitch, Is.Null);
            Assert.That(starts[1].InitialPitch!.Factor, Is.EqualTo(0.75));
            Assert.That(starts[1].InitialVolume, Is.EqualTo(0.5));
            Assert.That(events.All(e => e.InputTimestamp is null), Is.True, "promotion is a fresh onset");
            await dialog.HandleAuditionAsync(new PianoPreviewNoteOff(4) { IsMidi = true });
            Assert.That(events[^1].Target, Is.EqualTo(events[1].Target));
            await dialog.HandleAuditionAsync(new PianoPreviewStopAll());
            Assert.That(dialog.PreviewPlayback.HasVoices, Is.False);
        }
        finally
        {
            gate.Set();
            await pending;
            dialog.Close();
            await dialog.StopAuditionAsync();
        }
    }

	[AvaloniaTest]
	public void PendingConversionIsHistoryBoundaryButIdenticalEncodingIsNot()
	{
		var workspace = new DocumentWorkspace();
		var sample = Add(workspace.Document);
		workspace.RecordSongCheckpoint();
		var dialog = new SampleEditorDialog(workspace, sample);
		dialog.Show();
		try
		{
			dialog.CommitWaveformRegion(new SampleRegion(1, 3));
			using var identical = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample),
				Option(SampleConversionEncoding.WaveFloat32));
			Assert.That(dialog.CommitConversion(identical, out _, out var noOpError), Is.False);
			Assert.That(noOpError, Is.Null);
			Assert.That(sample.Region, Is.EqualTo(new SampleRegion(1, 3)));
			using var changed = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample),
				Option(SampleConversionEncoding.WavePcm8));
			Assert.That(dialog.CommitConversion(changed, out var result, out var failure), Is.True);
			Assert.That(failure, Is.Null);
			Assert.That(result.SongSaved, Is.False);
			Assert.That(workspace.TryUndoSong(), Is.False);
			Assert.That(workspace.TryRedoSong(), Is.False);
			Assert.That(sample.Region, Is.EqualTo(new SampleRegion(1, 3)));
			Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-converted.wav"));
		}
		finally { dialog.Close(); }
	}
}
