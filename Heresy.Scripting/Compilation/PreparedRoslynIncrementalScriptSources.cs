using System;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;

namespace Heresy.Scripting.Compilation;

/// <summary>
/// A snapshot-owned source resolver and streaming script compiler for
/// production recursive playback. Restricted scripts are prepared before
/// creating a timeline. Immutable compiled factories are shared only
/// between a definition version and its snapshots. Invocation-local
/// program state, RNG and timeline are never shared.
/// </summary>
/// <remarks>
/// Preparation takes a private copy of the supplied snapshot. Source edits
/// replace the authoring object's holder, leaving previously prepared
/// snapshots unchanged. A deterministic compilation failure is retained
/// in the appropriate slot and reported only when that source is requested.
/// No compilation or lock acquisition occurs during producer lookup.
/// </remarks>
public sealed class PreparedRoslynIncrementalScriptSources :
	IIncrementalInvocationResolver, IIncrementalScriptSourceCompiler
{
	private readonly SongDocument _document;
	private readonly ObjectId? _editorSequenceCallsites;
	private readonly ObjectId? _editorPatternCallsites;

	public PreparedRoslynIncrementalScriptSources(
		SongDocumentSnapshot snapshot, ObjectId? editorSequenceCallsites = null,
		ObjectId? editorPatternCallsites = null)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		_document = SongDocumentSnapshot.Create(snapshot.Document).Document;
		_editorSequenceCallsites = editorSequenceCallsites;
		_editorPatternCallsites = editorPatternCallsites;
		RoslynIncrementalScriptSourceCompiler compiler = new();
		foreach (SongObject source in _document.Objects.Values)
		{
			switch (source)
			{
				case ScriptPatternDefinition pattern:
				{
					bool instrumented = _editorPatternCallsites == pattern.Id;
					var cache = pattern.CompilationCache;
					if (!cache.IsPrepared(instrumented))
						cache.Prepare(instrumented,
							() => compiler.CompilePattern(pattern, instrumented));
					break;
				}
				case ScriptSequenceDefinition sequence:
				{
					bool instrumented = _editorSequenceCallsites == sequence.Id;
					var cache = sequence.CompilationCache;
					if (!cache.IsPrepared(instrumented))
						cache.Prepare(instrumented,
							() => compiler.CompileSequence(sequence, instrumented));
					break;
				}
			}
		}
	}

	public bool TryResolve(ObjectId id, out SongObject? source)
		=> _document.TryGet(id, out source);

	public IIncrementalRawPatternNoteGenerator CompilePattern(
		ScriptPatternDefinition source)
	{
		RequirePreparedSource(source);
		return source.CompilationCache.GetPrepared(_editorPatternCallsites == source.Id);
	}

	public ISequenceEntrySourceFactory CompileSequence(
		ScriptSequenceDefinition source)
	{
		RequirePreparedSource(source);
		return source.CompilationCache.GetPrepared(_editorSequenceCallsites == source.Id);
	}

	/// <summary>Create a fresh shared-clock coordinator from the prepared
	/// definitions, for realtime, offline or nested private playback.</summary>
	public IncrementalRecursiveTimeline CreateTimeline(SequencingContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		return new IncrementalRecursiveTimeline(context, this, this);
	}

	private void RequirePreparedSource(SongObject source)
	{
		ArgumentNullException.ThrowIfNull(source);
		if (!_document.TryGet(source.Id, out SongObject? prepared)
			|| !ReferenceEquals(prepared, source))
		{
			throw new ArgumentException(
				"Script source is not a definition owned by this prepared snapshot.",
				nameof(source));
		}
	}
}
