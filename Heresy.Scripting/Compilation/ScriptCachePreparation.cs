using System;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;

namespace Heresy.Scripting.Compilation;

/// <summary>
/// The common preparation boundary for version-local compiled script
/// holders. Never execute user programs here or read them for playback:
/// deterministic diagnostics are stored in the holder, not thrown by
/// preparation. Unexpected compiler failures still propagate.
/// </summary>
public static class ScriptCachePreparation
{
	public static void PreparePattern(ScriptPatternDefinition definition,
		bool instrumented, RoslynIncrementalScriptSourceCompiler compiler)
	{
		var cache = definition.CompilationCache;
		if (!cache.IsPrepared(instrumented))
			cache.Prepare(instrumented,
				() => compiler.CompilePattern(definition, instrumented));
	}

	public static void PrepareSequence(ScriptSequenceDefinition definition,
		bool instrumented, RoslynIncrementalScriptSourceCompiler compiler)
	{
		var cache = definition.CompilationCache;
		if (!cache.IsPrepared(instrumented))
			cache.Prepare(instrumented,
				() => compiler.CompileSequence(definition, instrumented));
	}

	public static void PrepareInstrumentSelector(ScriptInstrumentDefinition definition)
		=> PrepareScalar(definition.SelectorCompilationCache,
			() => ScriptCompiler.CompileInstrument(definition),
			program => program.SelectToneIndex);

	public static void PrepareInstrumentPitch(ScriptInstrumentDefinition definition)
		=> PrepareScalar(definition.PitchCompilationCache,
			() => ScriptCompiler.CompileInstrumentPitch(definition),
			program => program.GetPitchScale);

	public static void PrepareInstrumentNna(ScriptInstrumentDefinition definition)
		=> PrepareScalar(definition.NnaCompilationCache,
			() => ScriptCompiler.CompileInstrumentNna(definition),
			program => program.SelectNna);

	public static void PrepareEnvelope(ScriptEnvelopeDefinition definition)
		=> PrepareScalar(definition.CompilationCache,
			() => ScriptCompiler.CompileEnvelope(definition),
			program => program.Evaluate);

	private static void PrepareScalar<TProgram, TEvaluator>(
		PreparedScalarScriptCache<TEvaluator> cache,
		Func<ScriptCompilationResult<TProgram>> compile,
		Func<TProgram, TEvaluator> bind)
		where TProgram : class
		where TEvaluator : Delegate
	{
		if (cache.IsPrepared)
			return;
		cache.Prepare(() =>
		{
			ScriptCompilationResult<TProgram> compiled = compile();
			return compiled.Success && compiled.Program is TProgram program
				? (bind(program), null)
				: (null, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		});
	}
}
