using System;
using System.IO;
using System.Linq;

using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

/// <summary>AppKit's type-based filtering cannot distinguish arbitrary
/// JSON from the full .hm.json suffix. The accessory format selector
/// instead uses the same filename patterns as the other native pickers.</summary>
internal static class MacImportFilter
{
	internal static int InitialIndex(NativeSampleImportOptions options)
		=> options.SuggestedTypeIndex > 0 && options.SuggestedTypeIndex <= options.Filters.Count
			? options.SuggestedTypeIndex - 1 : 0;

	internal static bool Matches(NativeSampleImportFilter filter, string path)
		=> filter.Pattern.Split(';', StringSplitOptions.RemoveEmptyEntries)
			.Any(pattern => pattern is "*" or "*.*"
				|| (pattern.StartsWith("*.", StringComparison.Ordinal)
					&& Path.GetFileName(path).EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)));

	internal static SampleImportMode? ModeAtIndex(nint index)
		=> index >= 0 && index < SampleImportPicker.NativeActions.Count
			? SampleImportPicker.NativeActions[(int)index].Mode : null;
}
