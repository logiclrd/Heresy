using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Heresy.Core.Persistence;

/// <summary>
/// Shared leaf-name candidates for collision-safe asset placement. A
/// requested filename always comes first. Only on collision does an existing
/// canonical numeric suffix (-2, -3, ...) advance rather than nest.
/// No path probing, reservation, overwrite or mutation is performed here.
/// </summary>
internal static class AssetCollisionNames
{
	public static IEnumerable<string> Candidates(string preferredFileName)
	{
		yield return preferredFileName;
		string extension = Path.GetExtension(preferredFileName);
		string stem = preferredFileName[..^extension.Length];
		long suffix = 2;
		int dash = stem.LastIndexOf('-');
		if (dash > 0
			&& int.TryParse(stem.AsSpan(dash + 1), NumberStyles.None,
				CultureInfo.InvariantCulture, out int prior)
			&& prior >= 2
			&& stem.AsSpan(dash + 1).SequenceEqual(prior.ToString(CultureInfo.InvariantCulture)))
		{
			stem = stem[..dash];
			suffix = (long)prior + 1;
		}

		// Bound the number of probes, not the numeric suffix itself.
		for (int attempt = 1; attempt < 10000; attempt++, suffix++)
			yield return stem + "-" + suffix.ToString(CultureInfo.InvariantCulture) + extension;
	}
}
