using System.IO;
using System.Linq;

using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class PersistenceFileNamingTests
{
	[TestCase(null, "song")]
	[TestCase("song.hm", "song")]
	[TestCase("song.hm.json", "song")]
	[TestCase("Song.HM.JSON", "Song")]
	[TestCase("song.v2.hm.json", "song.v2")]
	[TestCase("song.hm.hm.json", "song.hm")]
	[TestCase(".hm.json", "song")]
	public void SongBasenameRemovesExactlyOneCompleteHeresySuffix(string? name, string expected)
	{
		string? path = name is null ? null : Path.Combine(Path.GetTempPath(), name);
		Assert.That(SongDocumentStorage.GetSongBaseName(path), Is.EqualTo(expected));
	}

	[TestCase("tone.wav", "tone-2.wav", "tone-3.wav")]
	[TestCase("1to8-2.wav", "1to8-3.wav", "1to8-4.wav")]
	[TestCase("tone-19.flac", "tone-20.flac", "tone-21.flac")]
	[TestCase("tone-01.wav", "tone-01-2.wav", "tone-01-3.wav")]
	[TestCase("tone-1.wav", "tone-1-2.wav", "tone-1-3.wav")]
	[TestCase("tone-2147483647.wav", "tone-2147483648.wav", "tone-2147483649.wav")]
	[TestCase("tone-2147483648.wav", "tone-2147483649.wav", "tone-2147483650.wav")]
	[TestCase("tone-v2.wav", "tone-v2-2.wav", "tone-v2-3.wav")]
	public void CollisionCandidatesPreservePreferredNameAndAdvanceCanonicalSuffix(
		string preferred, string second, string third)
	{
		Assert.That(AssetCollisionNames.Candidates(preferred).Take(3), Is.EqualTo(
			new[] { preferred, second, third }));
	}
}
