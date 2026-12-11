using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Heresy.Core.Envelopes;

namespace Heresy.UserInterface.EnvelopeEditing;

/// <summary>Editor-local text projection. Valid lines retain the exact node
/// and the tokens shown to the user; invalid lines retain their original
/// baseline and raw input. Inert lines never consume a node ordinal.</summary>
internal sealed class NodeEnvelopeTextState
{
	internal sealed record Line(string Text, EnvelopeNode? Node = null,
		string? TimeToken = null, string? ValueToken = null, bool Invalid = false);
	internal sealed record Acceptance(NodeEnvelopeTextState State,
		EnvelopeNode[] Nodes, int SustainStart, int SustainEnd, int Selected);

	private readonly Line[] _lines;
	private readonly string? _unmappedText;
	private readonly int _unmappedErrorOrdinal;
	internal string? StructuralError { get; }
	public int FirstErrorOrdinal => IsDesynchronized ? _unmappedErrorOrdinal
		: Array.FindIndex(_lines.Where(l => l.Node is not null).ToArray(), l => l.Invalid);
	public bool IsDesynchronized => _unmappedText is not null;
	public bool HasErrors => IsDesynchronized || _lines.Any(l => l.Invalid);
	public string Text => _unmappedText ?? string.Join("\n", _lines.Select(l => l.Text));
	public int Count => _lines.Count(l => l.Node is not null);
	public bool IsInvalid(int ordinal) => !IsDesynchronized && ordinal >= 0
		&& ordinal < Count && _lines.Where(l => l.Node is not null).ElementAt(ordinal).Invalid;
	private NodeEnvelopeTextState(Line[] lines, string? unmappedText = null,
		int errorOrdinal = -1, string? structuralError = null)
	{
		_lines = lines;
		_unmappedText = unmappedText;
		_unmappedErrorOrdinal = errorOrdinal;
		StructuralError = structuralError;
	}

	public static bool IsInert(string line) => string.IsNullOrWhiteSpace(line)
		|| line.TrimStart().StartsWith('#');
	public static string[] Split(string? text) => (text ?? "").Replace("\r\n", "\n").Split('\n');
	public static int EntryCount(string? text) => Split(text).Count(l => !IsInert(l));

	public static NodeEnvelopeTextState FromNodes(IReadOnlyList<EnvelopeNode> nodes)
		=> new(FormatLines(nodes));

	// An external accepted update wins over invalid local data, as in the
	// existing shared-editor contract. Keep inert slots when count permits.
	public NodeEnvelopeTextState ReplaceAccepted(IReadOnlyList<EnvelopeNode> nodes)
	{
		if (IsDesynchronized || nodes.Count != Count) return FromNodes(nodes);
		Line[] formatted = FormatLines(nodes);
		int slot = 0;
		return new(_lines.Select(l => l.Node is null ? l : formatted[slot++]).ToArray());
	}
	/// <summary>Whole-curve transforms retain inert text even when clipping
	/// removes a prefix or inserts a new zero-time boundary.</summary>
	public NodeEnvelopeTextState ReplaceTransformed(IReadOnlyList<EnvelopeNode> nodes,
		int firstRetainedIndex, bool insertedZero)
	{
		if (HasErrors) throw new InvalidOperationException("Correct invalid node data before scaling.");
		Line[] formatted = FormatLines(nodes);
		List<Line> lines = [];
		int old = 0, next = 0;
		foreach (Line line in _lines)
		{
			if (line.Node is null) { lines.Add(line); continue; }
			if (old++ < firstRetainedIndex) continue;
			if (next == 0 && insertedZero) lines.Add(formatted[next++]);
			lines.Add(formatted[next++]);
		}
		if (next != formatted.Length)
			throw new InvalidOperationException("Scale node mapping is inconsistent.");
		return new(lines.ToArray());
	}

	private static Line[] FormatLines(IReadOnlyList<EnvelopeNode> nodes)
	{
		string[] times = nodes.Select(n => ((decimal)n.Time.Ticks / TimeSpan.TicksPerSecond)
			.ToString("0.####", CultureInfo.InvariantCulture)).ToArray();
		var collisions = times.GroupBy(t => t).Where(g => g.Count() > 1)
			.Select(g => g.Key).ToHashSet();
		return nodes.Select((n, i) =>
		{
			string t = times[i];
			if (collisions.Contains(t) || (n.Time != TimeSpan.Zero && t == "0"))
				t = ((decimal)n.Time.Ticks / TimeSpan.TicksPerSecond)
					.ToString("0.#######", CultureInfo.InvariantCulture);
			string v = n.Value.ToString("0.####", CultureInfo.InvariantCulture);
			if (n.Value != 0 && double.TryParse(v, NumberStyles.Float,
				CultureInfo.InvariantCulture, out double rounded) && rounded == 0)
				v = n.Value.ToString("R", CultureInfo.InvariantCulture);
			return new Line(t + ", " + v, n, t, v);
		}).ToArray();
	}

	private static bool TryTokens(string raw, out string time, out string value)
	{
		string[] parts = raw.Split(',');
		time = parts[0].Trim();
		value = parts.Length == 2 ? parts[1].Trim() : "";
		return parts.Length == 2;
	}

	private static EnvelopeNode? Parse(string raw, Line? old)
	{
		if (!TryTokens(raw, out string t, out string v)) return null;
		try
		{
			TimeSpan time;
			if (old?.Node is EnvelopeNode baseline && t == old.TimeToken)
				time = baseline.Time;
			else if (decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture,
				out decimal seconds) && seconds >= 0)
				time = TimeSpan.FromTicks(checked((long)decimal.Round(seconds * TimeSpan.TicksPerSecond)));
			else if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture,
				out double doubleSeconds) && double.IsFinite(doubleSeconds) && doubleSeconds >= 0)
				time = TimeSpan.FromSeconds(doubleSeconds);
			else return null;
			double value;
			if (old?.Node is EnvelopeNode prior && v == old.ValueToken)
				value = prior.Value;
			else if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture,
				out value) || !double.IsFinite(value)) return null;
			return new EnvelopeNode(time, value);
		}
		catch (Exception e) when (e is ArgumentException or OverflowException) { return null; }
	}

	/// <summary>Resolve exact-token baselines before parsing. Equal counts
	/// use ordinal identity; structural changes reuse only unambiguous
	/// unchanged time tokens. Sort complete records, not bare coordinates.</summary>
	public Acceptance Accept(string? text, int sustainStart, int sustainEnd,
		EnvelopeSustainLoopMode mode, int selected)
	{
		string[] raw = Split(text);
		string[] input = raw.Where(l => !IsInert(l)).ToArray();
		Line[] old = _lines.Where(l => l.Node is not null).ToArray();
		bool sameCount = input.Length == old.Length;
		int[] map = Enumerable.Repeat(-1, input.Length).ToArray();
		var used = new HashSet<int>();
		// Match exact previous lines first, allowing a cut/pasted unchanged
		// line to move without losing the exact numerical representation.
		for (int i = 0; i < input.Length; i++)
		{
			if (!TryTokens(input[i], out string t, out string v)) continue;
			int[] matches = Enumerable.Range(0, old.Length).Where(j => !used.Contains(j)
				&& old[j].TimeToken == t && old[j].ValueToken == v).ToArray();
			if (matches.Length == 1) { map[i] = matches[0]; used.Add(matches[0]); }
		}
		for (int i = 0; i < input.Length; i++)
		{
			if (map[i] >= 0) continue;
			if (sameCount && !used.Contains(i))
			{
				map[i] = i; used.Add(i); continue;
			}
			if (!TryTokens(input[i], out string t, out _)) continue;
			int[] matches = Enumerable.Range(0, old.Length).Where(j => !used.Contains(j)
				&& old[j].TimeToken == t).ToArray();
			if (matches.Length == 1) { map[i] = matches[0]; used.Add(matches[0]); }
		}
		if (sameCount)
		{
			var remaining = new Queue<int>(Enumerable.Range(0, old.Length).Where(j => !used.Contains(j)));
			for (int i = 0; i < map.Length; i++)
				if (map[i] < 0) map[i] = remaining.Dequeue();
		}
		var candidate = new EnvelopeNode?[input.Length];
		var invalid = new bool[input.Length];
		for (int i = 0; i < input.Length; i++)
		{
			candidate[i] = Parse(input[i], map[i] < 0 ? null : old[map[i]]);
			invalid[i] = candidate[i] is null;
		}
		Acceptance Desync(int errorOrdinal, string reason) =>
			new(new NodeEnvelopeTextState(_lines, text ?? "", errorOrdinal, reason),
				old.Select(l => l.Node!).ToArray(), sustainStart, sustainEnd, -1);
		void Revert(int i)
		{
			invalid[i] = true;
			candidate[i] = old[map[i]].Node;
		}
		if (!sameCount && invalid.Any(b => b))
			return Desync(Array.FindIndex(invalid, b => b),
				"Expected a finite time,value pair with a nonnegative time.");

		if (sameCount)
		{
			for (int i = 0; i < invalid.Length; i++)
				if (invalid[i]) Revert(i);
			// Duplicate times and a missing zero cannot be repaired by
			// sorting. Restore edited participants to accepted coordinates,
			// retaining their raw input, and repeat until coherent.
			while (true)
			{
				var conflicts = candidate.Select((n, i) => (n: n!, i))
					.GroupBy(p => p.n.Time).Where(g => g.Count() > 1)
					.SelectMany(g => g.Select(p => p.i))
					.Where(i => candidate[i]!.Time != old[map[i]].Node!.Time).ToHashSet();
				if (!candidate.Any(n => n!.Time == TimeSpan.Zero))
					for (int i = 0; i < candidate.Length; i++)
						if (old[map[i]].Node!.Time == TimeSpan.Zero) conflicts.Add(i);
				if (conflicts.Count == 0) break;
				foreach (int i in conflicts) Revert(i);
			}
		}
		int[] order = Enumerable.Range(0, candidate.Length)
			.OrderBy(i => candidate[i]!.Time).ToArray();
		EnvelopeNode[] nodes = order.Select(i => candidate[i]!).ToArray();
		int MapEndpoint(int oldIndex)
		{
			int index = Array.FindIndex(order, i => map[i] == oldIndex);
			return index >= 0 ? index : oldIndex;
		}
		int start = MapEndpoint(sustainStart), end = MapEndpoint(sustainEnd);
		if (start > end) (start, end) = (end, start);
		try { NodeEnvelopeDefinition.Validate(nodes, start, end, mode); }
		catch (ArgumentException ex)
		{
			// All entries parsed, but the complete curve is invalid.
			// Point to the second occurrence of a duplicate time in
			// source order, or the first chronological node if zero is
			// missing. A sustain-index/count error has no exact node,
			// so select the last available entry as a useful anchor.
			var seen = new HashSet<TimeSpan>();
			int duplicate = Array.FindIndex(candidate, n => !seen.Add(n!.Time));
			int error = duplicate >= 0 ? duplicate
				: nodes.Length == 0 ? -1
				: nodes[0].Time != TimeSpan.Zero ? order[0]
				: Array.FindIndex(invalid, b => b);
			if (error < 0 && nodes.Length > 0) error = order[^1];
			return Desync(error, ex.Message);
		}
		Line[] formatted = FormatLines(nodes);
		for (int j = 0; j < order.Length; j++)
		{
			int i = order[j];
			if (invalid[i])
				formatted[j] = old[map[i]] with { Text = input[i], Invalid = true };
		}
		int slot = 0;
		Line[] lines = raw.Select(l => IsInert(l) ? new Line(l) : formatted[slot++]).ToArray();
		return new(new NodeEnvelopeTextState(lines), nodes, start, end,
			Array.IndexOf(order, selected));
	}

	/// <summary>Rewrite only the node slots, retaining comments, blank
	/// lines and invalid text. Graph structural edits supply exact indices.</summary>
	public NodeEnvelopeTextState ApplyGraphEdit(NodeEnvelopeGraphEdit edit)
	{
		if (IsDesynchronized) throw new InvalidOperationException("Invalid node data is out of sync.");
		var lines = _lines.ToList();
		List<int> Slots() => lines.Select((line, index) => (line, index))
			.Where(p => p.line.Node is not null).Select(p => p.index).ToList();
		var slots = Slots();
		if (edit.DeletedIndex is int deleted) lines.RemoveAt(slots[deleted]);
		if (edit.InsertedIndex is int inserted)
		{
			slots = Slots();
			int at = inserted < slots.Count ? slots[inserted] : lines.Count;
			lines.Insert(at, new Line("", edit.Nodes[inserted]));
		}
		slots = Slots();
		if (slots.Count != edit.Nodes.Count)
			return FromNodes(edit.Nodes); // unannotated external replacement
		Line[] formatted = FormatLines(edit.Nodes);
		for (int i = 0; i < slots.Count; i++)
		{
			Line previous = lines[slots[i]];
			lines[slots[i]] = previous.Invalid
				? previous with { Node = edit.Nodes[i] } : formatted[i];
		}
		return new NodeEnvelopeTextState(lines.ToArray());
	}
}
