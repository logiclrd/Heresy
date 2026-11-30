using System.Text.Json.Serialization;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Core.Sequences;

public sealed class ScriptSequenceDefinition : SequenceDefinition
{
	private string _source = string.Empty;

	public ScriptSequenceDefinition(ObjectId id, string name) : base(id, name) { }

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
	public PreparedScriptCache<ISequenceEntrySourceFactory> CompilationCache { get; private set; } = new();

	internal void ShareCompilationCacheFrom(ScriptSequenceDefinition original)
	{
		if (Source == original.Source)
			CompilationCache = original.CompilationCache;
	}
}
