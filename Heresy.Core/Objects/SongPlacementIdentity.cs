using System;
using System.Globalization;
using System.Linq;

using Heresy.Core.Samples;

namespace Heresy.Core.Objects;

/// <summary>
/// Authored placement identity, separate from encoded content and physical
/// asset paths. No filesystem or codec work; ordinary Save and Save As do
/// not mint placement edits. Empty covers documents with no explicit Moves.
/// </summary>
public sealed record SongPlacementIdentity
{
    private string Canonical { get; }

    private SongPlacementIdentity(string canonical) => Canonical = canonical;

    public static SongPlacementIdentity Empty { get; } = new(string.Empty);

    public static SongPlacementIdentity Capture(SongDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        string value = string.Join(";", document.Objects.Values.OfType<SampleDefinition>()
            .Where(sample => sample.AuthoredPlacement is not null)
            .OrderBy(sample => sample.Id.Value)
            .Select(sample => sample.Id.Value.ToString(CultureInfo.InvariantCulture)
                + ":" + sample.AuthoredPlacement!.EditId.ToString("N")));
        return value.Length == 0 ? Empty : new(value);
    }
}
