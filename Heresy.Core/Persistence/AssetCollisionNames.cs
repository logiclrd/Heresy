using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;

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
		BigInteger suffix = 2;
		int dash = stem.LastIndexOf('-');
		if (dash > 0
			&& BigInteger.TryParse(stem[(dash + 1)..], NumberStyles.None,
				CultureInfo.InvariantCulture, out BigInteger prior)
			&& prior >= 2
			&& stem[(dash + 1)..] == prior.ToString(CultureInfo.InvariantCulture))
		{
			stem = stem[..dash];
			suffix = prior + 1;
		}

		// Bound the number of probes, not the numeric suffix itself.
		for (int attempt = 1; attempt < 10000; attempt++, suffix++)
			yield return stem + "-" + suffix.ToString(CultureInfo.InvariantCulture) + extension;
	}
}
