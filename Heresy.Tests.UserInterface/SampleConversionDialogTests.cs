using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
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
			var qualified = dialog.CurrentCandidate;
			await dialog.SelectAsync(fail);
			Assert.That(dialog.CurrentCandidate, Is.Null);
			Assert.That(dialog._ok.IsEnabled, Is.False);
			Assert.That(() => sample.CreateConversionPreview(qualified!), Throws.TypeOf<ObjectDisposedException>());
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
