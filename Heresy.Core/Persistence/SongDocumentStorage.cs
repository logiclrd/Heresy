using System;
using System.IO;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Scripting;

namespace Heresy.Core.Persistence;

/// <summary>
/// Selects the transparent .hm.json or consolidated .hm persistence form.
/// </summary>
public static class SongDocumentStorage
{
	public static void Save(
		string path,
		SongDocument document,
		JsonAssetPathMode jsonPathMode = JsonAssetPathMode.Relative,
		IScriptObjectReferenceAnalyzer? scriptReferenceAnalyzer = null,
		string? sourceManifestPath = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(document);

		if (IsPackagePath(path))
		{
			SongDocumentPackage.Save(path, document, scriptReferenceAnalyzer, sourceManifestPath);
			return;
		}
		if (IsJsonPath(path))
		{
			SongDocumentJson.Save(path, document, jsonPathMode, scriptReferenceAnalyzer, sourceManifestPath);
			return;
		}

		throw new NotSupportedException(
			"Heresy songs must use the .hm or .hm.json extension.");
	}

	public static SongDocument Load(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		if (IsPackagePath(path))
			return SongDocumentPackage.Load(path);
		if (IsJsonPath(path))
			return SongDocumentJson.Load(path);

		throw new NotSupportedException(
			"Heresy songs must use the .hm or .hm.json extension.");
	}


	public static Task<SongDocument> LoadWithRecoveryAsync(
		string path,
		Func<SampleAssetRecoveryRequest, Task<string?>> locateAsync)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(locateAsync);
		if (IsPackagePath(path))
			return SongDocumentPackage.LoadWithRecoveryAsync(path, locateAsync);
		if (IsJsonPath(path))
			return SongDocumentJson.LoadWithRecoveryAsync(path, locateAsync);

		throw new NotSupportedException(
			"Heresy songs must use the .hm or .hm.json extension.");
	}

	public static JsonAssetPathMode DetectJsonPathMode(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		if (!IsJsonPath(path))
			throw new ArgumentException("The path must identify a .hm.json file.", nameof(path));
		return SongDocumentJson.DetectPathMode(path);
	}

	/// <summary>Logical song basename, without either complete Heresy suffix.
	/// Also supplies the default name for an untitled song.</summary>
	public static string GetSongBaseName(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return "song";
		string name = Path.GetFileName(path);
		string stem = IsJsonPath(name) ? name[..^".hm.json".Length]
			: Path.GetFileNameWithoutExtension(name);
		return string.IsNullOrWhiteSpace(stem) ? "song" : stem;
	}

	public static bool IsPackagePath(string path)
		=> path.EndsWith(".hm", StringComparison.OrdinalIgnoreCase);

	public static bool IsJsonPath(string path)
		=> path.EndsWith(".hm.json", StringComparison.OrdinalIgnoreCase);
}
