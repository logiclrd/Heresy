using System;
using System.Text.Json.Serialization;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Core.Envelopes;

/// <summary>
/// Persistent restricted-C# scalar expression. The expression receives
/// elapsedSeconds (active envelope time) and releaseSeconds (-1 until
/// Note Off, then elapsed active time since Note Off). No user script is
/// executed by the Core document model.
/// </summary>
public sealed class ScriptEnvelopeDefinition : EnvelopeDefinition
{
	public ScriptEnvelopeDefinition(ObjectId id, string name) : base(id, name) { }

	/// <summary>
	/// Single deterministic double-valued expression. An empty expression is
	/// invalid when preparing playback.
	/// </summary>
	private string _source = "releaseSeconds < 0 ? 1.0 : 0.0";

	public string Source
	{
		get => _source;
		set
		{
			if (_source == value) return;
			_source = value;
			CompilationCache = new();
		}
	}

	[JsonIgnore]
	public PreparedScalarScriptCache<Func<double, double, double>> CompilationCache { get; private set; } = new();

	internal void ShareCompilationCacheFrom(ScriptEnvelopeDefinition original)
	{
		if (Source == original.Source)
			CompilationCache = original.CompilationCache;
	}

	/// <summary>
	/// A promised bound for the release in active-envelope time. The renderer
	/// enforces silence after this duration; null denotes an unbounded release
	/// and cannot be used to predict voice retirement.
	/// </summary>
	public TimeSpan? ReleaseDuration { get; set; }
}
