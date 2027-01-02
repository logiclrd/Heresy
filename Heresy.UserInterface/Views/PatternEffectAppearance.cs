using System;
using System.Linq;
using Avalonia.Media;

namespace Heresy.UserInterface.Views;

/// <summary>Shared tracker sticker dimensions and palette for the drawing surface and native menus.</summary>
internal static class PatternEffectAppearance
{
	internal const double TabWidth = 52;
	internal const double RevealWidth = 5;
	internal const double EdgeWidth = 16;

	private static readonly Color[] Palette =
	[
		Color.FromRgb(73, 91, 171),
		Color.FromRgb(0, 121, 107),
		Color.FromRgb(123, 31, 162),
		Color.FromRgb(216, 67, 21),
		Color.FromRgb(57, 73, 171),
		Color.FromRgb(93, 64, 55),
		Color.FromRgb(69, 90, 100),
		Color.FromRgb(85, 139, 47),
		Color.FromRgb(158, 157, 36),
		Color.FromRgb(0, 105, 92),
		Color.FromRgb(94, 53, 177),
		Color.FromRgb(198, 40, 40),
	];

	internal static System.Collections.Generic.IReadOnlyList<Color> PaletteForTesting => Array.AsReadOnly(Palette);

    internal static readonly IBrush UnselectedTabBrush = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
    private static readonly IBrush[] PaletteBrushes = Palette.Select(color => (IBrush)new SolidColorBrush(color)).ToArray();
    internal static IBrush BrushFor(int key) => PaletteBrushes[Math.Abs(key % Palette.Length)];
}
