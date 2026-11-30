using System.Text.Json.Serialization;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Core.Patterns;

/// <summary>
/// Persistent source for a scripted pattern. Heresy scripting is intentionally
/// compiled outside Heresy.Core so Core has no Roslyn dependency.
/// </summary>
public sealed class ScriptPatternDefinition : PatternDefinition
{
	private string _source = string.Empty;

	public ScriptPatternDefinition(ObjectId id, string name) : base(id, name) { }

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
	public PreparedScriptCache<IIncrementalRawPatternNoteGenerator> CompilationCache { get; private set; } = new();

	protected override void OnDimensionsChanged(int previousRowCount, int previousChannelCount)
		=> CompilationCache = new();

	// The snapshot's persisted inputs must match before sharing even an
	// empty holder. This is not used for ordinary user-authored copies.
	internal void ShareCompilationCacheFrom(ScriptPatternDefinition original)
	{
		if (Source == original.Source && RowCount == original.RowCount
			&& ChannelCount == original.ChannelCount)
			CompilationCache = original.CompilationCache;
	}
}
