using System;
using System.Diagnostics;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.Core.Objects;
using Heresy.Playback;
using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Views;

/// <summary>UI-thread presenter for the current preparation operation.
/// The polling caller owns document identity and supplies a monotonic
/// timestamp. Phase/count updates do not restart the visibility delay;
/// replacement or completion retires the previous presentation immediately.</summary>
public sealed class PreparationStatusIndicator : Grid
{
	public static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(150);
	public static readonly TimeSpan CompletionHold = TimeSpan.FromSeconds(1);

	private readonly TextBlock _label = new()
	{
		FontWeight = FontWeight.Bold,
		VerticalAlignment = VerticalAlignment.Center,
		Margin = new Thickness(12, 0, 0, 0),
		IsVisible = false,
		IsHitTestVisible = false,
	};
	private readonly ClassicCompilationProgressBar _bar = new()
	{
		VerticalAlignment = VerticalAlignment.Center,
	};

	private SongDocument? _document;
	private bool _demand;
	private long _generation;
	private long _firstObserved;

	public PreparationStatusIndicator()
	{
		Height = ClassicCompilationProgressBar.OuterHeight;
		HorizontalAlignment = HorizontalAlignment.Stretch;
		Focusable = false;
		IsHitTestVisible = false;
		IsVisible = false;
		Children.Add(_bar);
	}

	// The label stays in the ordinary status bar so the dedicated
	// progress row can be entirely filled by the framed bar.
	public TextBlock StatusLabel => _label;

	public void Reset()
	{
		_document = null;
		IsVisible = false;
		_label.IsVisible = false;
		_label.Text = "";
		_bar.SetProgress(0, 0);
	}

	public void Update(SongDocument document, DocumentCompilationState warmup,
		PlaybackPreparationStatus? demand, long now,
		PlaybackPreparationStatus? completedDemand = null)
	{
		bool isDemand = demand is not null && ReferenceEquals(demand.Document, document);
		long generation;
		string label;
		int completed = 0, total = 0;

		if (isDemand)
		{
			var state = demand!.State;
			generation = state.Generation;
			switch (state.Phase)
			{
				case PlaybackPreparationPhase.CompilingScripts:
					label = "Compiling scripts…";
					completed = state.Completed;
					total = state.Total;
					break;
				case PlaybackPreparationPhase.CompilingExpressions:
					label = "Compiling expressions…";
					break;
				default:
					label = "Preparing audio…";
					break;
			}
		}
		else if (warmup.Running)
		{
			generation = warmup.Generation;
			label = "Compiling scripts…";
			if (warmup.Progress is { } progress)
			{
				completed = progress.Completed;
				total = progress.Total;
			}
		}
		else
		{
			// Fast compilation can begin and finish between polls. Use
			// explicit successful terminal records, never disappearance
			// of an active request as evidence of completion.
			var finished = ReferenceEquals(completedDemand?.Document, document)
				? completedDemand?.State : null;
			long? warmupAt = warmup.CompletedAt;
			long? demandAt = finished?.CompletedAt;
			long? completedAt = demandAt.HasValue
				&& (!warmupAt.HasValue || demandAt.Value >= warmupAt.Value)
				? demandAt : warmupAt;
			if (completedAt is long at
				&& Stopwatch.GetElapsedTime(at, now) < CompletionHold)
			{
				_label.Text = "Compilation complete";
				_bar.SetProgress(1, 1);
				_label.IsVisible = true;
				IsVisible = true;
			}
			else
				Reset();
			return;
		}

		if (!ReferenceEquals(_document, document) || _demand != isDemand || _generation != generation)
		{
			Reset();
			_document = document;
			_demand = isDemand;
			_generation = generation;
			_firstObserved = now;
		}

		if (!IsVisible && Stopwatch.GetElapsedTime(_firstObserved, now) < ShowDelay)
			return;

		// Empty indeterminate bar is intentional, not an invented percent.
		_label.Text = total > 0 ? $"{label} {completed}/{total}" : label;
		_bar.SetProgress(completed, total);
		_label.IsVisible = true;
		IsVisible = true;
	}
}
