using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
	internal readonly CheckBox _group = new() { Content = "_Group", IsChecked = true };
	internal readonly ComboBox _bitrateMode = new()
	{
		ItemsSource = new[] { "VBR", "CBR" }, SelectedIndex = 0,
		VerticalAlignment = VerticalAlignment.Center,
	};
	internal readonly Button _bitrateHeader = new();
	// Only retain one scalar per successfully qualified setting, never
	// its obsolete encoded candidate or decoded PCM.
	private readonly Dictionary<SampleConversionOption, double> _measuredRates = new();
	private readonly Dictionary<SampleConversionOption, TextBlock> _rateCells = new();
	internal readonly Button _ok = new() { Content = "O_K", IsEnabled = false };
	private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
	internal readonly PianoTestControl _piano;
	private readonly ClassicCompilationProgressBar _progress = new()
	{
		IsVisible = false, VerticalAlignment = VerticalAlignment.Bottom,
	};
	private readonly DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(100) };
	private int _phase, _phaseStart, _phaseEnd;
	private SampleConversionCandidate? _candidate;
	private CancellationTokenSource? _cancellation;
	private readonly PianoPreviewPlaybackController _preview;
	private readonly SampleSound _originalSound;
	private SampleSound? _audibleSound;
	private bool _closed, _populating, _ascending = true;
	private long _generation;

	public SampleConversionDialog(SampleDefinition sample, SampleHistoryPayload source,
		PatternLiveAuditionActions? audition, Func<Task>? globalStop,
		Func<SampleHistoryPayload, SampleConversionOption, CancellationToken, IProgress<SampleConversionProgress>?, SampleConversionCandidate>? prepare = null)
	: this(sample, source, audition, globalStop, prepare, DialogActionPolicy.Current)
	{ }

	internal SampleConversionDialog(SampleDefinition sample, SampleHistoryPayload source,
		PatternLiveAuditionActions? audition, Func<Task>? globalStop,
		Func<SampleHistoryPayload, SampleConversionOption, CancellationToken, IProgress<SampleConversionProgress>?, SampleConversionCandidate>? prepare, DialogActionOrder policy)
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
		// The initial audition uses the already hydrated, immutable source PCM.
		// No target encoding is needed to start notes with the original geometry.
		_originalSound = new SampleSound(sample, new InMemorySampleDataProvider().GetSampleData(sample));
		_audibleSound = _originalSound;
		_preview = new PianoPreviewPlaybackController(_source.Id, PianoPreviewPlaybackController.SampleVoiceIdBase,
			audition, globalStop: globalStop,
			onError: ReportAuditionError,
			prepareSamplePreview: () => _audibleSound);
		_piano = new PianoTestControl(HandleAuditionAsync,
			() => _preview.HasVoices, StopAuditionAsync,
			additionalAuditionTarget: _options);
		_animation.Tick += (_, _) => _progress.SetIndeterminatePhase(_phase++, _phaseStart, _phaseEnd, 100);
		_status.Text = OriginalStatus;
		_options.SelectionChanged += async (_, _) =>
		{
			if (_populating) return;
			if (_options.SelectedItem is ListBoxItem { DataContext: SampleConversionOption option })
				await SelectAsync(option);
			else await ClearSelectionAsync();
		};
		_group.IsCheckedChanged += (_, _) => Resort();
		_bitrateMode.SelectionChanged += async (_, _) => await ChangeBitrateModeAsync();
		_bitrateHeader.Click += (_, _) =>
		{
			_ascending = !_ascending;
			Resort();
		};
		Populate(null);
		_ok.Click += (_, _) => AcceptCandidate();
		// The format list may handle Enter before the Window's default
		// button sees it. Route plain Enter from that list to the same
		// acceptance path, but never accept an unqualified candidate.
		AddHandler(InputElement.KeyDownEvent, (_, e) =>
		{
			if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None
				|| !_options.IsKeyboardFocusWithin || !_ok.IsEnabled)
				return;
			e.Handled = true;
			AcceptCandidate();
		}, RoutingStrategies.Tunnel);

		Button cancel = new() { Content = "Ca_ncel" };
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
			_ = _preview.CloseAsync();
			_audibleSound = null;
		};

		Grid header = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,175"), ColumnSpacing = 8 };
		header.Children.Add(new TextBlock { Text = "Format / encoding", FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) });
		_group.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(_group, 1);
		header.Children.Add(_group);
		Grid.SetColumn(_bitrateMode, 2);
		header.Children.Add(_bitrateMode);
		_bitrateHeader.HorizontalAlignment = HorizontalAlignment.Stretch;
		Grid.SetColumn(_bitrateHeader, 3);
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
		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(_ok, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));
		Content = DialogActionLayout.Create(content, buttons, new Thickness(16));
	}

	private void AcceptCandidate()
	{
		if (_closed || _candidate is not { } candidate || !_ok.IsEnabled)
			return;
		_candidate = null;
		Close(candidate);
	}

	private static Grid RowGrid() => new() { ColumnDefinitions = new ColumnDefinitions("*,175") };

	private SampleConversionBitrate? DisplayBitrate(SampleConversionOption option) =>
		_measuredRates.TryGetValue(option, out double actual)
			? new SampleConversionBitrate(actual, SampleConversionBitrateKind.Actual)
			: option.InitialBitrate(_source.Pcm);

	private static void SetRateText(TextBlock cell, SampleConversionBitrate? bitrate)
	{
		if (bitrate is not { } rate)
		{
			cell.Text = "Unknown";
			ToolTip.SetTip(cell, "No bitrate estimate is available until conversion completes.");
			return;
		}
		string value = (rate.BitsPerSecond / 1000.0).ToString("N1", CultureInfo.CurrentCulture);
		var (text, explanation) = rate.Kind switch
		{
			SampleConversionBitrateKind.Nominal => ($"{value} nominal", "Nominal audio payload bitrate, excluding container overhead."),
			SampleConversionBitrateKind.Estimated => ($"{value} est.", "Estimated bitrate. Actual compression depends on this Sample."),
			SampleConversionBitrateKind.Actual => ($"{value} actual", "Measured bitrate of the last qualified candidate, including container overhead."),
			_ => throw new InvalidOperationException("Unknown bitrate kind."),
		};
		cell.Text = text;
		ToolTip.SetTip(cell, explanation);
	}

	private void RecordActualBitrate(SampleConversionCandidate candidate)
	{
		_measuredRates[candidate.Option] = candidate.ActualBitrate;
		if (_rateCells.TryGetValue(candidate.Option, out var cell))
			SetRateText(cell, DisplayBitrate(candidate.Option));
		// Update in place: do not move the row under the pointer, recreate
		// list items, or change the current selection/audition generation.
	}

	private SampleConversionBitrateMode BitrateMode => _bitrateMode.SelectedIndex == 1
		? SampleConversionBitrateMode.Cbr : SampleConversionBitrateMode.Vbr;

	private SampleConversionOption? SelectedOption =>
		(_options.SelectedItem as ListBoxItem)?.DataContext as SampleConversionOption;

	private void Resort() => Populate(SelectedOption);

	private async Task ChangeBitrateModeAsync()
	{
		if (_closed) return;
		var selected = SelectedOption;
		bool hidden = selected is not null && !selected.IsVisibleIn(BitrateMode);
		// Populate suppresses list SelectionChanged. A shared PCM/FLAC
		// option keeps its exact generation, voices, progress and candidate.
		Populate(hidden ? null : selected);
		if (hidden) await ClearSelectionAsync();
	}

	private static string FormatGroup(SampleConversionOption option) =>
		(option.Container == SampleConversionContainer.Aifc
			? SampleConversionContainer.Aiff : option.Container).ToString();

	private void Populate(SampleConversionOption? selected)
	{
		_populating = true;
		try
		{
			_bitrateHeader.Content = _ascending ? "_Bitrate (kb/s) ↑" : "_Bitrate (kb/s) ↓";
			var supported = SampleAudioCodec.ConversionOptions.Where(option => option.IsVisibleIn(BitrateMode)
				&& option.SupportsSource(_source.Pcm))
				.Select(option => (Option: option, Rate: DisplayBitrate(option)));
			// Sort by the best value available when the user explicitly sorts.
			// Groups always ascend alphabetically, independently of bitrate direction.
			// Within each group (or the combined list), unknown rates stay last
			// and equal rates retain declaration order.
			bool group = _group.IsChecked == true;
			var knownFirst = supported
				.OrderBy(entry => group ? FormatGroup(entry.Option) : string.Empty, StringComparer.Ordinal)
				.ThenBy(entry => !entry.Rate.HasValue);
			var ordered = _ascending
				? knownFirst.ThenBy(entry => entry.Rate?.BitsPerSecond)
				: knownFirst.ThenByDescending(entry => entry.Rate?.BitsPerSecond);
			_rateCells.Clear();
			var items = ordered.Select(entry =>
			{
				var option = entry.Option;
				Grid row = RowGrid();
				row.Children.Add(new TextBlock { Text = option.Format });
				TextBlock rate = new()
				{
					HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 16, 0),
				};
				SetRateText(rate, entry.Rate);
				_rateCells.Add(option, rate);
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
    internal PianoPreviewPlaybackController PreviewPlayback => _preview;
    internal PianoTestControl PianoTest => _piano;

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
		_progress.IsVisible = true;
		_animation.Stop();
		_progress.SetProgress(0, 100);
		string RetainedAudition() => _audibleSound is not null
            ? " Test uses the last ready audio."
            : " Test notes wait silently for ready audio.";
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
			bool published = await _preview.ReplaceSampleSoundingPcmAsync(sound, () => IsCurrent(generation),
				() => _audibleSound = sound);
			if (!IsCurrent(generation)) return;
			RecordActualBitrate(candidate);
			_status.Text = $"{candidate.ByteCount:N0} bytes • {candidate.ActualBitrate / 1000:N1} kb/s actual • "
				+ (candidate.IsIdenticalEncoding ? "Identical encoding (no change)."
					: candidate.IsBitExact ? "Decoded PCM is bit-exact."
					: candidate.Option.IsLossy ? "Decoded PCM differs (lossy compression)."
					: "Decoded PCM differs (integer quantization/clipping).")
				+ (published ? string.Empty : " Could not update the existing audition voices. F8 stops them.");
			_candidate = candidate;
			candidate = null;
			_ok.IsEnabled = true;
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
		catch (Exception ex)
		{
			if (IsCurrent(generation))
            {
                _audibleSound = null;
                _status.Text = $"Conversion failed: {ex.Message}";
                await _preview.StopOwnVoicesAsync();
            }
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

	private void ReportAuditionError(string error)
	{
		if (!_closed) _status.Text = error;
	}

	private string OriginalStatus =>
		$"Original: {_source.Encoding.Bytes.Length:N0} bytes. Select an encoding to prepare the full asset.";

	internal async Task ClearSelectionAsync()
	{
		if (_closed) return;
		long generation = ++_generation;
		_cancellation?.Cancel();
		_candidate?.Dispose();
		_candidate = null;
		_ok.IsEnabled = false;
		_animation.Stop();
		_progress.IsVisible = false;
		// No format selected means audition the original. Use the same ordered
		// replacement as candidate publication so latched voices stay in place.
		bool published = await _preview.ReplaceSampleSoundingPcmAsync(_originalSound, () => IsCurrent(generation),
			() => _audibleSound = _originalSound);
		if (!IsCurrent(generation)) return;
		_status.Text = OriginalStatus
			+ (published ? string.Empty : " Could not update the existing audition voices. F8 stops them.");
	}

	private bool IsCurrent(long generation) => !_closed && generation == _generation;

	// Hold, Latch, MIDI and F8 all share the ordered preview lifetime.
	internal Task HandleAuditionAsync(PianoPreviewEvent evt)
		=> _closed
			? Task.CompletedTask : _preview.HandleAsync(evt);

	internal async Task StopAuditionAsync()
	{
		await _preview.StopOwnVoicesAsync();
		if (_closed) _audibleSound = null;
	}
}
