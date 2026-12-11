using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Envelopes;

namespace Heresy.UserInterface.EnvelopeEditing;

public enum NodeEnvelopeScaleMode
{
	Multiply,
	MultiplyPercent,
	Translate,
	NormalizeStart,
	NormalizeEnd,
}

/// <summary>Pure, validated whole-curve transformations. Surviving node
/// identities are retained; clipping removes only a prefix and may insert
/// an interpolated boundary point. Time is quantized once to TimeSpan ticks.</summary>
public static class NodeEnvelopeScale
{
	public sealed record Result(EnvelopeNode[] Nodes, int SustainStart,
		int SustainEnd, int Selected, int FirstRetainedIndex, bool InsertedZero);

	public static Result Transform(NodeEnvelopeDefinition envelope,
		NodeEnvelopeScaleMode mode, double time, double value, int selected = -1)
	{
		ArgumentNullException.ThrowIfNull(envelope);
		if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
		if (!double.IsFinite(time) || !double.IsFinite(value))
			throw new ArgumentException("Scale Time and Value must be finite.");
		var source = envelope.Nodes;
		int first = 0;
		bool inserted = false;
		List<EnvelopeNode> result = [];
		if (mode == NodeEnvelopeScaleMode.MultiplyPercent)
		{
			time /= 100;
			value /= 100;
			mode = NodeEnvelopeScaleMode.Multiply;
		}
		try
		{
			switch (mode)
			{
				case NodeEnvelopeScaleMode.Multiply:
					if (time < 0 || (time == 0 && source.Count > 1))
						throw new ArgumentException("Time multiplier must be positive for a nonzero time domain.");
					foreach (var node in source)
						result.Add(new(TimeSpan.FromTicks(RoundTicks(node.Time.Ticks * (decimal)time)), node.Value * value));
					break;

				case NodeEnvelopeScaleMode.Translate:
					// Quantize the common translation once, so relative time
					// distances between retained nodes stay exact.
					decimal delta = decimal.Round((decimal)time * TimeSpan.TicksPerSecond);
					while (first < source.Count && source[first].Time.Ticks + delta < 0)
						first++;
					if (first == source.Count)
						throw new ArgumentException("Translation would remove every Envelope node.");
					decimal firstTime = source[first].Time.Ticks + delta;
					if (firstTime > 0)
					{
						double boundary = 0;
						if (first > 0)
						{
							var a = source[first - 1];
							var b = source[first];
							double fraction = (double)((-delta - a.Time.Ticks)
								/ (b.Time.Ticks - (decimal)a.Time.Ticks));
							// Convex interpolation avoids an overflowing b-a.
							boundary = a.Value * (1 - fraction) + b.Value * fraction + value;
						}
						result.Add(new(TimeSpan.Zero, boundary));
						inserted = true;
					}
					for (int i = first; i < source.Count; i++)
						result.Add(new(TimeSpan.FromTicks(RoundTicks(source[i].Time.Ticks + delta)),
							source[i].Value + value));
					break;

				case NodeEnvelopeScaleMode.NormalizeStart:
				case NodeEnvelopeScaleMode.NormalizeEnd:
					if (time < 0 || value < 0)
						throw new ArgumentException("Normalization Time and Value must be nonnegative.");
					long duration = source[^1].Time.Ticks;
					long target = RoundTicks((decimal)time * TimeSpan.TicksPerSecond);
					if (duration == 0 && target != 0)
						throw new ArgumentException("A zero-duration Envelope cannot be normalized to a nonzero time domain.");
					if (duration != 0 && target == 0)
						throw new ArgumentException("Normalization would collapse distinct node times.");
					double min = source.Min(n => n.Value), max = source.Max(n => n.Value);
					if (min == max && value != 0)
						throw new ArgumentException("A constant Envelope cannot be normalized to a nonzero value range.");
					double anchor = mode == NodeEnvelopeScaleMode.NormalizeStart
						? source[0].Value : source[^1].Value;
					double width = max - min;
					// For extreme finite values, normalize the operands
					// before subtraction when their range overflows double.
					double divisor = double.IsFinite(width) ? 1 : Math.Max(Math.Abs(min), Math.Abs(max));
					double scaledWidth = max / divisor - min / divisor;
					foreach (var node in source)
					{
						long ticks = duration == 0 ? 0 : node.Time.Ticks == duration ? target
							: RoundTicks((decimal)node.Time.Ticks / duration * target);
						double v = value == 0 || scaledWidth == 0 || node.Value == anchor ? 0
							: ((node.Value / divisor - anchor / divisor) / scaledWidth) * value;
						result.Add(new(TimeSpan.FromTicks(ticks), v));
					}
					break;
			}
		}
		catch (OverflowException ex)
		{
			throw new ArgumentException("Scale time is outside the representable Envelope time range.", ex);
		}

		int Map(int index) => index < first ? 0 : index - first + (inserted ? 1 : 0);
		int start = Map(envelope.SustainStartIndex);
		int end = Map(envelope.SustainEndIndex);
		EnvelopeNode[] nodes = result.ToArray();
		NodeEnvelopeDefinition.Validate(nodes, start, end, envelope.SustainLoopMode);
		return new(nodes, start, end, selected < 0 ? -1 : Map(selected), first, inserted);
	}

	private static long RoundTicks(decimal ticks)
		=> checked((long)decimal.Round(ticks));
}
