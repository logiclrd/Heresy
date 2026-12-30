using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.Views;

// Both native and surface context menus use exactly the same command list,
// swatches and guarded actions. The caller owns target/session validity.
internal readonly record struct EffectMenuActions(
    Action<int, ExpandedEffectField> Selection,
    Action<int> EditNative,
    Action<int, bool> InsertNative,
    Action InsertNativeEmpty,
    Action CopyStack,
    Action PasteStack,
    Action<int> Delete,
    Action<int, bool> Insert,
    Action<int?, bool, char> InsertTracker);

internal static class PatternEffectMenuItems
{
	public static object[] BuildContextMenuItems(EffectMenuActions actions,
		int index,
		PatternEffectViewModel effect, Func<bool> valid)
	{
		Ui1Diagnostics.Menu();
		MenuItem insertTrackerBefore =
			new() { Header = "Insert Tracker Slot Before" };
		insertTrackerBefore.Click += (_, _) => { if (valid()) actions.Insert(index, false); };

		MenuItem insertTrackerAfter =
			new() { Header = "Insert Tracker Slot After" };
		insertTrackerAfter.Click += (_, _) => { if (valid()) actions.Insert(index, true); };

		MenuItem insertNativeBefore =
			new() { Header = "Insert Native Effect Before..." };
		insertNativeBefore.Click += (_, _) => { if (valid()) actions.InsertNative(index, false); };

		MenuItem insertNativeAfter =
			new() { Header = "Insert Native Effect After..." };
		insertNativeAfter.Click += (_, _) => { if (valid()) actions.InsertNative(index, true); };

		MenuItem copyStack = new() { Header = "Copy Effect Stack" };
		copyStack.Click += (_, _) => { if (valid()) actions.CopyStack(); };

		MenuItem pasteStack = new() { Header = "Paste Effect Stack" };
		pasteStack.Click += (_, _) => { if (valid()) actions.PasteStack(); };

		MenuItem delete = new() { Header = "Delete" };
		delete.Click += (_, _) => { if (valid()) actions.Delete(index); };

		List<object> items = [];
		if (!effect.IsTrackerStyle)
		{
			MenuItem edit =
				new()
				{
					Header = "Edit Parameters...",
				};
			edit.Click += (_, _) =>
			{
				if (!valid()) return;
				actions.Selection(index, ExpandedEffectField.Native);
				actions.EditNative(index);
			};
			items.Add(edit);
			items.Add(new Separator());
		}
		items.Add(copyStack);
		items.Add(pasteStack);
		items.Add(new Separator());
		items.Add(BuildPopulatedTrackerPicker(actions, index, valid));
		items.Add(insertTrackerBefore);
		items.Add(insertTrackerAfter);
		items.Add(insertNativeBefore);
		items.Add(insertNativeAfter);
		items.Add(new Separator());
		items.Add(delete);

		return items.ToArray();
	}

	public static object[] BuildEmptyContextMenuItems(EffectMenuActions actions, Func<bool> valid)
	{
		Ui1Diagnostics.Menu();
		MenuItem pasteStack = new() { Header = "Paste Effect Stack" };
		pasteStack.Click += (_, _) => { if (valid()) actions.PasteStack(); };
		MenuItem insertNative = new() { Header = "Insert Native Effect..." };
		insertNative.Click += (_, _) => { if (valid()) actions.InsertNativeEmpty(); };
		return
		[
			pasteStack,
			new Separator(),
			BuildTrackerPicker(command => { if (valid()) actions.InsertTracker(null, false, command); }),
			insertNative,
		];
	}

	/// <summary>
	/// In a populated stack, menu placement is relative to the *clicked*
	/// sticker, never whichever item last held the keyboard cursor. Keep
	/// the existing blank-slot and native-effect actions alongside it.
	/// </summary>
	private static MenuItem BuildPopulatedTrackerPicker(EffectMenuActions actions, int effectIndex, Func<bool> valid)
		=> new()
		{
			Header = "Insert Tracker Effect...",
			ItemsSource = new[]
			{
				BuildTrackerPicker(
					command => { if (valid()) actions.InsertTracker(effectIndex, false, command); },
					"Before selected"),
				BuildTrackerPicker(
					command => { if (valid()) actions.InsertTracker(effectIndex, true, command); },
					"After selected"),
			},
		};

	private static MenuItem BuildTrackerCommandChoice(
		TrackerEffectCommand descriptor, Action<char> onChosen)
	{
		Ui1Diagnostics.Choice();
		MenuItem item = new()
		{
			Header = descriptor.DisplayName,
			// The swatch uses exactly the same palette and key as the
			// effect sticker, without compromising menu text contrast.
			Icon = new Border
			{
				Width = 12,
				Height = 12,
				CornerRadius = new CornerRadius(2),
				Background = PatternEffectStripControl.BrushFor(PatternEffectCodec.TrackerColorKey(
					descriptor.Letter)),
			},
		};
		item.Click += (_, _) => onChosen(descriptor.Letter);
		return item;
	}

	private static MenuItem BuildTrackerPicker(
		Action<char> onChosen, string header = "Insert Tracker Effect...")
		=> new()
		{
			Header = header,
			ItemsSource = PatternEffectCodec.TrackerCommands
				.Select(descriptor => BuildTrackerCommandChoice(descriptor, onChosen))
				.ToArray(),
		};

}
