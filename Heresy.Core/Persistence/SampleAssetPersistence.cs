using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;

namespace Heresy.Core.Persistence;

/// <summary>
/// Bridges encoded sample persistence and live decoded PCM. This layer is used
/// only while loading, importing, or saving a song; realtime playback must not
/// call it.
/// </summary>
internal static class SampleAssetPersistence
{
	public static void HydratePersistedSamples(
		SongDocument document, IReadOnlyDictionary<ObjectId, string>? renamedCandidates = null)
	{
		ArgumentNullException.ThrowIfNull(document);

		foreach (SampleDefinition sample in
			document.Objects.Values.OfType<SampleDefinition>())
		{
			ExternalAssetReference asset =
				sample.Asset
					?? throw new InvalidDataException(
						$"Persisted sample '{sample.Name}' ({sample.Id}) has no encoded asset identity.");

			HydrateExactOrRenamed(document, sample, asset, renamedCandidates);
		}
	}


	/// <summary>
	/// Decode into a staged document, consulting the UI only when the original
	/// encoded asset is missing, unreadable or fails its integrity check.
	/// Replacements must pass the original SHA-256 (if present) and decode
	/// successfully. Ordinary references become song-owned pending bytes;
	/// explicit links retain the selected external replacement.
	/// </summary>
	public static async Task HydratePersistedSamplesWithRecoveryAsync(
		SongDocument document,
		Func<SampleAssetRecoveryRequest, Task<string?>> locateAsync,
		IReadOnlyDictionary<ObjectId, string>? renamedCandidates = null)
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(locateAsync);

		foreach (SampleDefinition sample in
			document.Objects.Values.OfType<SampleDefinition>())
		{
			ExternalAssetReference asset =
				sample.Asset
					?? throw new InvalidDataException(
						$"Persisted sample '{sample.Name}' ({sample.Id}) has no encoded asset identity.");

			Exception failure;
			try
			{
				HydrateExactOrRenamed(document, sample, asset, renamedCandidates);
				continue;
			}
			catch (Exception ex) when (IsRecoverableAssetFailure(ex))
			{
				failure = ex;
			}

			// The UI can offer another file or stop. Bound faulty callback loops
			// even if a noninteractive caller returns the same invalid path.
			bool recovered = false;
			for (int attempt = 0; attempt < 32; attempt++)
			{
				string? selected = await locateAsync(
					new SampleAssetRecoveryRequest(
						sample.Id,
						sample.Name,
						asset.FullPath,
						asset.Sha256,
						failure.Message) { IsLinked = asset.IsLinked });
				if (string.IsNullOrWhiteSpace(selected))
					throw new OperationCanceledException("Sample asset recovery was canceled.");

				try
				{
					string fullPath = Path.GetFullPath(selected);
					byte[] bytes = asset.IsLinked ? File.ReadAllBytes(fullPath) : ReadAllBytes(fullPath);
					string hash = Hash(bytes);
					if (!string.IsNullOrWhiteSpace(asset.Sha256)
						&& !string.Equals(asset.Sha256, hash, StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidDataException(
							$"Selected replacement '{fullPath}' does not match the original SHA-256.");
					}

					// Decode before publishing any replacement to this sample.
					// Imported encoding is retained for a later package/JSON
					// save regardless of whether the selected file disappears.
					if (asset.IsLinked)
				{
					sample.RelinkExternalEncoding(fullPath, bytes);
					document.RequiresManifestRepair = true;
				}
				else
					sample.ReplaceImportedEncoding(Path.GetFileName(fullPath), bytes);
					recovered = true;
					break;
				}
				catch (Exception ex) when (IsRecoverableAssetFailure(ex)
					|| ex is NotSupportedException
					|| ex is ArgumentException)
				{
					failure = ex;
				}
			}

			if (!recovered)
			{
				throw new InvalidDataException(
					$"Could not recover sample '{sample.Name}' ({sample.Id}) after 32 attempts.",
					failure);
			}
		}
	}

	// Both load routes use the same exact-first rule. Only the absence
	// of an exact reference, established by the resolver, can authorize
	// a single candidate. Integrity failures of existing files never do.
	private static void HydrateExactOrRenamed(SongDocument document, SampleDefinition sample,
		ExternalAssetReference asset, IReadOnlyDictionary<ObjectId, string>? renamedCandidates)
	{
		try
		{
			HydrateVerified(sample, asset);
		}
		catch (Exception original) when ((original is FileNotFoundException or DirectoryNotFoundException)
			&& !asset.IsLinked && renamedCandidates is not null && renamedCandidates.TryGetValue(sample.Id, out _))
		{
			string candidate = renamedCandidates![sample.Id];
			if (string.IsNullOrWhiteSpace(asset.Sha256))
				throw new InvalidDataException(
					$"Original asset '{asset.FullPath}' is missing. Candidate '{candidate}' requires confirmation because the manifest has no SHA-256.", original);
			try
			{
				HydrateVerified(sample, asset with { FullPath = candidate });
			}
			catch (Exception ex) when (IsRecoverableAssetFailure(ex)
				|| ex is NotSupportedException or ArgumentException)
			{
				throw new InvalidDataException(
					$"Original asset '{asset.FullPath}' is missing. Expected-path candidate '{candidate}' was rejected: {ex.Message}", original);
			}
			document.RequiresManifestRepair = true;
		}
	}

	private static void HydrateVerified(SampleDefinition sample, ExternalAssetReference asset)
	{
		PendingSampleAsset encoding = new(asset.FullPath,
			asset.IsLinked ? File.ReadAllBytes(asset.FullPath) : ReadAllBytes(asset.FullPath));
		string hash = encoding.Sha256;
		if (!string.IsNullOrWhiteSpace(asset.Sha256)
			&& !string.Equals(asset.Sha256, hash, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException(
				$"Persisted sample asset '{asset.FullPath}' changed: its SHA-256 does not match the song manifest.");
		SamplePcmData pcm = SampleAudioCodec.Decode(encoding.Bytes.Span, asset.FullPath);
		sample.SetLoadedPcm(pcm, asset with { Sha256 = hash }, encoding);
	}

	private static bool IsRecoverableAssetFailure(Exception exception)
		=> exception is IOException
			or UnauthorizedAccessException
			or InvalidDataException;

	// Preserve the original exception type, message and stack (including
	// existing transaction cleanup wrappers). Record the actual failing
	// Sample at the validation boundary instead of inferring it from paths.
	private sealed record SaveFailureContext(ObjectId Id, string Name);

	internal static T WithSaveContext<T>(SampleDefinition sample, Func<T> operation)
	{
		try
		{
			return operation();
		}
		catch (Exception ex) when (IsRecoverableAssetFailure(ex) || ex is InvalidOperationException
			or ArgumentException or NotSupportedException or System.Security.SecurityException)
		{
			if (!ex.Data.Contains(typeof(SaveFailureContext)))
				ex.Data[typeof(SaveFailureContext)] = new SaveFailureContext(sample.Id, sample.Name);
			throw;
		}
	}

	internal static void WithSaveContext(SampleDefinition sample, Action operation)
		=> WithSaveContext(sample, () =>
		{
			operation();
			return true;
		});

	internal static string DescribeMoveFailure(Exception failure, ObjectId movingSample)
	{
		for (Exception? current = failure; current is not null; current = current.InnerException)
			if (current.Data[typeof(SaveFailureContext)] is SaveFailureContext context)
				return context.Id == movingSample ? failure.Message
					: $"There is a problem with another sample.\n\nSample: {context.Name} (Object ID {context.Id})\nProblem: {failure.Message}";
		return failure.Message;
	}

	public static void VerifyPersistedAssetsForSave(
		SongDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);

		foreach (SampleDefinition sample in
			document.Objects.Values.OfType<SampleDefinition>())
		{
			if (sample.PendingAsset is not null)
				continue;

			WithSaveContext(sample, () =>
			{
				ExternalAssetReference asset =
					sample.Asset
						?? throw new InvalidOperationException(
							$"Sample '{sample.Name}' ({sample.Id}) has neither a persisted encoded asset nor pending encoded bytes.");

				string actualHash =
					ExternalAssetIntegrity.ComputeSha256(
						asset);
				if ((!string.IsNullOrWhiteSpace(asset.Sha256)
					&& !string.Equals(asset.Sha256, actualHash, StringComparison.OrdinalIgnoreCase))
					|| (asset.IsLinked && sample.RetainedEncoding is PendingSampleAsset retained
						&& !string.Equals(retained.Sha256, actualHash, StringComparison.OrdinalIgnoreCase)))
				{
					throw new InvalidOperationException(
						$"Sample asset '{asset.FullPath}' changed since it was loaded or saved. The persisted encoding will not be reused.");
				}

				if (string.IsNullOrWhiteSpace(asset.Sha256))
				{
					sample.Asset =
						asset with
						{
							Sha256 = actualHash,
						};
				}
			});
		}
	}

	public static byte[] ReadAllBytes(
		string fullPath)
	{
		using Stream source =
			ExternalAssetIntegrity.OpenRead(fullPath);
		using MemoryStream destination = new();
		source.CopyTo(destination);
		return destination.ToArray();
	}

	public static string Hash(
		ReadOnlySpan<byte> bytes)
		=> Convert.ToHexString(
			SHA256.HashData(bytes))
				.ToLowerInvariant();
}
