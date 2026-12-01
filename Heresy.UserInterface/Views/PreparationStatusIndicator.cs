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
public sealed class PreparationStatusIndicator : StackPanel
{
	public static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(150);

	private readonly TextBlock _label = new()
	{
		FontWeight = FontWeight.Bold,
		VerticalAlignment = VerticalAlignment.Center,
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
		Orientation = Orientation.Horizontal;
		Spacing = 6;
		Margin = new Thickness(12, 0, 0, 0);
		VerticalAlignment = VerticalAlignment.Center;
		Focusable = false;
		IsHitTestVisible = false;
		IsVisible = false;
		Children.Add(_label);
		Children.Add(_bar);
	}

	public void Reset()
	{
		_document = null;
		IsVisible = false;
		_label.Text = "";
		_bar.SetProgress(0, 0);
	}

	public void Update(SongDocument document, DocumentCompilationState warmup,
		PlaybackPreparationStatus? demand, long now)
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
		IsVisible = true;
	}
}
