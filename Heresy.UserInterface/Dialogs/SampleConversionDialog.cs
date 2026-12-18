using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Heresy.Core.Samples;
using Heresy.Playback;
using Heresy.Render.Samples;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Conversion selection is a disposable generation, not an edit.
/// Only OK transfers the current qualified candidate to the caller.</summary>
internal sealed class SampleConversionDialog : Window
{
	private readonly SampleDefinition _sample;
	private readonly SampleHistoryPayload _source;
	private readonly Func<SampleHistoryPayload, SampleConversionOption, CancellationToken, IProgress<SampleConversionProgress>?, SampleConversionCandidate> _prepare;
	// Printable tracker keys belong to the shared audition keyboard, not
	// ListBox text-search (which can receive separate TextInput events).
	internal readonly ListBox _options = new() { IsTextSearchEnabled = false };
	internal readonly Button _bitrateHeader = new();
	internal readonly Button _ok = new() { Content = "OK", IsEnabled = false };
	private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
	private readonly PianoTestControl _piano;
	private readonly ClassicCompilationProgressBar _progress = new()
	{
		IsVisible = false, VerticalAlignment = VerticalAlignment.Bottom,
	};
	private readonly DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(100) };
	private int _phase, _phaseStart, _phaseEnd;
	private SampleConversionCandidate? _candidate;
	private CancellationTokenSource? _cancellation;
	private readonly PianoPreviewPlaybackController _preview;
	private SampleSound? _audibleSound;
	private bool _closed, _populating, _ascending = true;
	private long _generation;

	public SampleConversionDialog(SampleDefinition sample, SampleHistoryPayload source,
		PatternLiveAuditionActions? audition, Func<Task>? globalStop,
		Func<SampleHistoryPayload, SampleConversionOption, CancellationToken, IProgress<SampleConversionProgress>?, SampleConversionCandidate>? prepare = null)
	{
		_sample = sample;
		_source = source;
		_prepare = prepare ?? SampleAudioCodec.PrepareConversion;
		Title = $"Convert Sample — {sample.Name}";
		Width = 640;
		Height = 420;
		MinWidth = 520;
		MinHeight = 350;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		_preview = new PianoPreviewPlaybackController(_source.Id, PianoPreviewPlaybackController.SampleVoiceIdBase,
			audition, globalStop: globalStop,
			onError: error => { if (!_closed && _candidate is not null) _status.Text = error; },
			prepareSamplePreview: () => _audibleSound ?? throw new InvalidOperationException("No qualified audition candidate."));
		_piano = new PianoTestControl(HandleAuditionAsync,
			() => _preview.HasVoices, StopAuditionAsync,
			additionalAuditionTarget: _options) { IsEnabled = false };
		_animation.Tick += (_, _) => _progress.SetIndeterminatePhase(_phase++, _phaseStart, _phaseEnd, 100);
		_status.Text = $"Original: {source.Encoding.Bytes.Length:N0} bytes. Select an encoding to prepare the full asset.";
		_options.SelectionChanged += async (_, _) =>
		{
			if (_populating) return;
			if (_options.SelectedItem is ListBoxItem { DataContext: SampleConversionOption option })
				await SelectAsync(option);
			else ClearSelection();
		};
		_bitrateHeader.Click += (_, _) =>
		{
			var selected = (_options.SelectedItem as ListBoxItem)?.DataContext as SampleConversionOption;
			_ascending = !_ascending;
			Populate(selected);
		};
		Populate(null);
		_ok.Click += (_, _) =>
		{
			if (_closed || _candidate is not { } candidate) return;
			_candidate = null;
			Close(candidate);
		};
		Button cancel = new() { Content = "Cancel" };
		cancel.Click += (_, _) => Close();
		DialogActionLayout.ConfigureButtons(_ok, cancel);
		Closed += (_, _) =>
		{
			_closed = true;
			_generation++;
			_cancellation?.Cancel();
			_animation.Stop();
			_candidate?.Dispose();
			_candidate = null;
			_ = StopAuditionAsync();
		};

		Grid header = RowGrid();
		header.Children.Add(new TextBlock { Text = "Format / encoding", FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) });
		_bitrateHeader.HorizontalAlignment = HorizontalAlignment.Stretch;
		Grid.SetColumn(_bitrateHeader, 1);
		header.Children.Add(_bitrateHeader);
		Grid test = new();
		test.Children.Add(_piano);
		test.Children.Add(_progress);
		Grid content = new()
		{
			RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 6,
		};
		Grid.SetRow(header, 0); content.Children.Add(header);
		Grid.SetRow(_options, 1); content.Children.Add(_options);
		Grid.SetRow(_status, 2); content.Children.Add(_status);
		Grid.SetRow(test, 3); content.Children.Add(test);
		StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
		buttons.Children.Add(cancel); buttons.Children.Add(_ok);
		Content = DialogActionLayout.Create(content, buttons, new Thickness(16));
	}

	private static Grid RowGrid() => new() { ColumnDefinitions = new ColumnDefinitions("*,145") };

	private void Populate(SampleConversionOption? selected)
	{
		_populating = true;
		try
		{
			_bitrateHeader.Content = _ascending ? "Bitrate (kb/s) ↑" : "Bitrate (kb/s) ↓";
			var supported = SampleAudioCodec.ConversionOptions.Where(option => option.SupportsSource(_source.Pcm));
			// Unknown compressed bitrates remain at the end in declaration order
			// in both directions; completion never moves the selected row.
			var knownFirst = supported.OrderBy(option => !option.NominalBitrate(_source.Pcm).HasValue);
			var ordered = _ascending
				? knownFirst.ThenBy(option => option.NominalBitrate(_source.Pcm))
				: knownFirst.ThenByDescending(option => option.NominalBitrate(_source.Pcm));
			var items = ordered.Select(option =>
			{
				Grid row = RowGrid();
				row.Children.Add(new TextBlock { Text = option.Format });
				TextBlock rate = new()
				{
					Text = option.NominalBitrate(_source.Pcm) is long bitrate
						? (bitrate / 1000.0).ToString("N1", CultureInfo.CurrentCulture) : "Unknown",
					HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 16, 0),
				};
				Grid.SetColumn(rate, 1); row.Children.Add(rate);
				return new ListBoxItem { Content = row, DataContext = option,
					HorizontalContentAlignment = HorizontalAlignment.Stretch };
			}).ToArray();
			_options.ItemsSource = items;
			_options.SelectedItem = items.FirstOrDefault(item => Equals(item.DataContext, selected));
		}
		finally { _populating = false; }
	}

	internal SampleConversionCandidate? CurrentCandidate => _candidate;

	internal async Task SelectAsync(SampleConversionOption option)
	{
		if (_closed) return;
		long generation = ++_generation;
		_cancellation?.Cancel();
		var cancellation = new CancellationTokenSource();
		_cancellation = cancellation;
		_candidate?.Dispose();
		_candidate = null;
		_ok.IsEnabled = false;
		_piano.IsEnabled = false;
		_progress.IsVisible = true;
		_animation.Stop();
		_progress.SetProgress(0, 100);
		string RetainedAudition() => _preview.HasVoices ? " Existing notes retain the last ready audio." : string.Empty;
		_status.Text = $"Encoding {option.Format}…" + RetainedAudition();
		Progress<SampleConversionProgress> progress = new(update =>
		{
			if (!IsCurrent(generation) || !ReferenceEquals(_cancellation, cancellation)) return;
			_status.Text = (update.Phase == SampleConversionPhase.Encoding
				? $"Encoding {option.Format}…" : "Decoding and verifying candidate…") + RetainedAudition();
			if (update.Percent is null)
			{
				var (start, end) = option.ProgressRange(update.Phase);
				if (!_animation.IsEnabled || _phaseStart != start || _phaseEnd != end)
					_phase = 0;
				(_phaseStart, _phaseEnd) = (start, end);
				_progress.SetIndeterminatePhase(_phase++, start, end, 100);
				_animation.Start();
			}
			else
			{
				_animation.Stop();
				_progress.SetProgress(option.OverallProgress(update), 100);
			}
		});
		SampleConversionCandidate? candidate = null;
		try
		{
			candidate = await Task.Run(() => _prepare(
				_source, option, cancellation.Token, progress), cancellation.Token);
			if (!IsCurrent(generation)) return;
			var preview = _sample.CreateConversionPreview(candidate);
			var sound = new SampleSound(preview, new InMemorySampleDataProvider().GetSampleData(preview));
			// Existing voices keep the previous immutable PCM until this
			// generation is qualified. The ordered batch replaces their sound
			// without restarting or changing any invocation state.
			bool published = await _preview.ReplaceSampleSoundingPcmAsync(sound, () => IsCurrent(generation));
			if (!IsCurrent(generation)) return;
			_audibleSound = sound;
			_status.Text = $"{candidate.ByteCount:N0} bytes • {candidate.ActualBitrate / 1000:N1} kb/s actual • "
				+ (candidate.IsIdenticalEncoding ? "Identical encoding (no change)."
					: candidate.IsBitExact ? "Decoded PCM is bit-exact." : "Decoded PCM differs (integer quantization/clipping).")
				+ (published ? string.Empty : " Could not update the existing audition voices. F8 stops them.");
			_candidate = candidate;
			candidate = null;
			_ok.IsEnabled = true;
			_piano.IsEnabled = true;
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
		catch (Exception ex)
		{
			if (IsCurrent(generation)) _status.Text = $"Conversion failed: {ex.Message}" + RetainedAudition();
		}
		finally
		{
			candidate?.Dispose();
			if (ReferenceEquals(_cancellation, cancellation)) _cancellation = null;
			cancellation.Dispose();
			if (IsCurrent(generation))
			{
				_animation.Stop();
				_progress.IsVisible = false;
			}
		}
	}

	private void ClearSelection()
	{
		if (_closed) return;
		_generation++;
		_cancellation?.Cancel();
		_candidate?.Dispose();
		_candidate = null;
		_ok.IsEnabled = false;
		_piano.IsEnabled = false;
		_ = StopAuditionAsync();
		_animation.Stop();
		_progress.IsVisible = false;
		_status.Text = "Select an encoding to prepare the full asset.";
	}

	private bool IsCurrent(long generation) => !_closed && generation == _generation;

	// Release and F8 remain available while the next candidate is busy.
	internal Task HandleAuditionAsync(PianoPreviewEvent evt)
		=> _closed || (evt is PianoPreviewNoteOn && _candidate is null)
			? Task.CompletedTask : _preview.HandleAsync(evt);

	internal async Task StopAuditionAsync()
	{
		var sound = _audibleSound;
		await _preview.StopOwnVoicesAsync();
		if (ReferenceEquals(_audibleSound, sound)) _audibleSound = null;
	}
}
