using System;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;

namespace Heresy.UserInterface.Documents;

/// <summary>Capture the destination across modal picker
/// awaits. A stale selection must never be applied to a different song.</summary>
internal sealed record SampleImportContext(SongDocument Document, string? Path,
	JsonAssetPathMode? Mode, uint Revision)
{
	internal static SampleImportContext Capture(DocumentWorkspace workspace)
		=> new(workspace.Document, workspace.FilePath, workspace.JsonPathMode,
			workspace.Document.DocumentRevision);

	internal void RequireCurrent(DocumentWorkspace workspace)
	{
		if (!ReferenceEquals(workspace.Document, Document) || workspace.FilePath != Path
			|| workspace.JsonPathMode != Mode || workspace.Document.DocumentRevision != Revision)
			throw new InvalidOperationException("The song changed while selecting Samples. Please import again.");
	}
}
