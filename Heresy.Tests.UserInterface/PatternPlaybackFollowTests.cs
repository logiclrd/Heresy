using System.Linq;

using Avalonia.Input;

using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

using Heresy.UserInterface.Keyboard;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternPlaybackFollowTests
{
	[TestCase(PhysicalKey.NumPadDecimal, KeyModifiers.None)]
	
	[TestCase(PhysicalKey.ScrollLock, KeyModifiers.None)]
	public void UnmodifiedPhysicalShortcutsToggleFollow(
		PhysicalKey key, KeyModifiers modifiers)
		=> Assert.That(PatternPlaybackFollowKeyboard.IsToggle(key, modifiers),
			Is.True);

	[Test]
	public void PrimaryFPhysicalShortcutTogglesFollow()
		=> Assert.That(PatternPlaybackFollowKeyboard.IsToggle(
			PhysicalKey.F, ApplicationShortcutKeys.PrimaryModifier), Is.True);

	[TestCase(PhysicalKey.Backquote, KeyModifiers.None)]
	[TestCase(PhysicalKey.Period, KeyModifiers.None)]
	[TestCase(PhysicalKey.Comma, KeyModifiers.None)]
	[TestCase(PhysicalKey.NumPadDecimal, KeyModifiers.Shift)]
	[TestCase(PhysicalKey.NumPadDecimal, KeyModifiers.Control)]
	[TestCase(PhysicalKey.F, KeyModifiers.None)]
	[TestCase(PhysicalKey.F, KeyModifiers.Control | KeyModifiers.Shift)]
	[TestCase(PhysicalKey.ScrollLock, KeyModifiers.Alt)]
	public void NoteEntryAndOtherModifierCombosRemainUntouched(
		PhysicalKey key, KeyModifiers modifiers)
		=> Assert.That(PatternPlaybackFollowKeyboard.IsToggle(key, modifiers),
			Is.False);

	[TestCase(true, ".", true)]
	[TestCase(true, ",", true)]
	[TestCase(false, ".", false)]
	[TestCase(false, ",", false)]
	[TestCase(true, "x", false)]
	public void NumpadDecimalTextIsConsumedWithoutSwallowingMainPeriod(
		bool held, string text, bool expected)
		=> Assert.That(
			PatternPlaybackFollowKeyboard.IsNumpadDecimalText(held, text),
			Is.EqualTo(expected));

	[TestCase(140, 100, 500, 90)]
	[TestCase(10, 100, 500, 0)]
	[TestCase(495, 100, 500, 400)]
	[TestCase(200, 100, 70, 0)]
	[TestCase(75, 100, 100, 0)]
	public void PlaybackRowCentersInViewportWithNaturalEdgeClamping(
		double rowCenter, double viewport, double extent,
		double expectedOffset)
		=> Assert.That(
			PatternPlaybackFollowScroll.CenteredOffset(
				rowCenter, viewport, extent),
			Is.EqualTo(expectedOffset).Within(1e-10));

	// Viewport [100,200], center 150, unless specified otherwise.
	[TestCase(110, 130, 100, 100, 100, 500, 100)] // above center
	[TestCase(140, 160, 130, 100, 100, 500, 100)] // exactly centered
	[TestCase(150, 170, 140, 100, 100, 500, 110)] // cross center
	[TestCase(150, 170, 150, 100, 100, 500, 110)] // leave center
	[TestCase(170, 190, 160, 100, 100, 500, 120)] // preserve lower position
	[TestCase(155, 175, 190, 100, 100, 500, 75)] // signed backwards delta
	[TestCase(120, 140, 180, 100, 100, 500, 100)] // backwards above center
	[TestCase(90, 110, 120, 100, 100, 500, 50)] // partly off top
	[TestCase(190, 210, 180, 100, 100, 500, 150)] // partly off bottom
	[TestCase(0, 20, 180, 100, 100, 500, 0)] // wrap
	[TestCase(480, 500, 100, 100, 100, 500, 400)] // end clamp
	[TestCase(420, 440, 480, 400, 100, 500, 400)] // above center near end
	[TestCase(470, 490, 460, 400, 100, 500, 400)] // delta clamps
	[TestCase(70, 230, 120, 100, 100, 500, 100)] // oversized row
	[TestCase(175, 195, double.NaN, 100, 100, 500, 135)] // no prior geometry
	[TestCase(176, 196, 151, 100, 100, 500, 135)] // actual separator delta
	public void OrdinaryFollowUsesPreScrollGeometry(double top, double bottom,
		double previous, double current, double viewport, double extent, double expected)
		=> Assert.That(PatternPlaybackFollowScroll.FollowOffset(
			new(top, bottom), previous, current, viewport, extent),
			Is.EqualTo(expected).Within(1e-10));

	[TestCase(110, 130, 100)]
	[TestCase(170, 190, 100)]
	[TestCase(100, 120, 100)]
	[TestCase(180, 200, 100)]
	[TestCase(90, 110, 90)]
	[TestCase(190, 210, 110)]
	[TestCase(20, 40, 20)]
	[TestCase(270, 290, 190)]
	[TestCase(70, 230, 100)]
	[TestCase(0, 100, 0)]
	[TestCase(300, 480, 300)]
	public void InitialF7RevealsMinimally(double top, double bottom, double expected)
		=> Assert.That(PatternPlaybackFollowScroll.FollowOffset(
			new(top, bottom), null, 100, 100, 500, initialF7: true),
			Is.EqualTo(expected).Within(1e-10));

	[Test]
	public void FirstAdvanceAfterInitialF7UsesOrdinaryRules()
	{
		double offset = PatternPlaybackFollowScroll.FollowOffset(new(170, 190),
			null, 100, 100, 500, initialF7: true);
		Assert.That(offset, Is.EqualTo(100));
		Assert.That(PatternPlaybackFollowScroll.FollowOffset(new(180, 200),
			180, offset, 100, 500), Is.EqualTo(110));
		Assert.That(PatternPlaybackFollowScroll.FollowOffset(new(120, 140),
			180, offset, 100, 500), Is.EqualTo(100));
	}

	// Viewport [100,200], center 150. The adjacency flag represents
	// display order, not a fixed distance between row centers.
	[TestCase(180, 200, 200, 220, true, 500, 120)] // exactly bottom, fully offscreen successor
	[TestCase(175, 195, 195, 215, true, 500, 120)] // partly offscreen successor
	[TestCase(180, 200, 235, 255, true, 500, 155)] // actual separator gap
	[TestCase(180, 200, 235, 255, false, 500, 195)] // discontinuous jump
	[TestCase(180, 200, 180, 220, true, 500, 150)] // taller successor cannot fit at same position
	[TestCase(185, 205, 205, 225, true, 500, 165)] // old row already clipped
	[TestCase(130, 150, 220, 240, true, 500, 180)] // prior above center
	[TestCase(140, 160, 220, 240, true, 500, 180)] // prior exactly centered
	[TestCase(180, 200, 200, 220, true, 220, 120)] // at extent end
	[TestCase(175, 195, 195, 215, true, 215, 115)] // clamped tracking still fully visible
	[TestCase(180, 200, 90, 110, false, 500, 50)] // backwards offscreen
	public void AdjacentBottomEdgeAdvancesPreservePositionWhenPossible(
		double oldTop, double oldBottom, double top, double bottom,
		bool adjacent, double extent, double expected)
	{
		var prior = new PatternPlaybackFollowScroll.RowBounds(oldTop, oldBottom);
		Assert.That(PatternPlaybackFollowScroll.FollowOffset(new(top, bottom), prior.Center,
			100, 100, extent, immediatePredecessor: adjacent ? prior : null),
			Is.EqualTo(expected).Within(1e-10));
	}

	[Test]
	public void F7BottomRevealContinuesTrackingForSuccessiveRows()
	{
		var prior = new PatternPlaybackFollowScroll.RowBounds(220, 240);
		double offset = PatternPlaybackFollowScroll.FollowOffset(prior, null,
			100, 100, 500, initialF7: true);
		Assert.That(offset, Is.EqualTo(140));
		for (int i = 1; i <= 5; i++)
		{
			var next = new PatternPlaybackFollowScroll.RowBounds(
				220 + 20 * i, 240 + 20 * i);
			offset = PatternPlaybackFollowScroll.FollowOffset(next, prior.Center,
				offset, 100, 500, immediatePredecessor: prior);
			Assert.That(offset, Is.EqualTo(140 + 20 * i));
			Assert.That(next.Bottom - offset, Is.EqualTo(100));
			prior = next;
		}
	}

	[TestCase(190, 100, 100, 79, 500, 121)] // lower half, shrink
	[TestCase(190, 121, 79, 100, 500, 100)] // exact reverse
	[TestCase(130, 100, 100, 79, 500, 100)] // upper half
	[TestCase(150, 100, 100, 79, 500, 110.5)] // midpoint, shrink
	[TestCase(150, 110.5, 79, 100, 500, 100)] // midpoint, expand
	[TestCase(150.0000001, 100, 100, 79, 500, 110.5000001)] // exactly center the slightly displaced anchor
	[TestCase(145, 100, 100, 79, 500, 105.5)] // upper anchor reaches center
	[TestCase(155, 100, 100, 79, 500, 115.5)] // lower anchor reaches center
	[TestCase(130, 100, 100, 40, 500, 110)] // severe shrink, upper
	[TestCase(170, 100, 100, 40, 500, 150)] // severe shrink, lower
	[TestCase(115, 100, 60, 100, 500, 100)] // expand, upper
	[TestCase(145, 100, 60, 100, 500, 60)] // expand, lower, below old center but above new center without adjustment
	[TestCase(30, 0, 60, 100, 500, 0)] // centered expansion clamps at start
	[TestCase(470, 440, 60, 100, 500, 400)] // centered expansion clamps at end
	[TestCase(240, 100, 100, 79, 500, 100)] // offscreen below
	[TestCase(90, 100, 100, 79, 500, 100)] // offscreen above
	[TestCase(200, 100, 100, 79, 500, 121)] // at bottom
	[TestCase(490, 400, 100, 79, 500, 421)] // end clamp on shrink
	[TestCase(490, 421, 79, 100, 500, 400)] // end clamp on grow
	[TestCase(45, 0, 60, 100, 500, 0)] // start clamp on grow
	[TestCase(55, 0, 100, 79, 70, 0)] // no overflow
	[TestCase(double.NaN, 100, 100, 79, 500, 100)] // missing geometry
	[TestCase(190, 100, 0, 79, 500, 100)] // initial measure
	public void ViewportResizePreservesVisibleAnchorEdge(
		double center, double offset, double oldHeight, double newHeight,
		double extent, double expected)
		=> Assert.That(PatternPlaybackFollowScroll.ResizeOffset(
			center, offset, oldHeight, newHeight, extent), Is.EqualTo(expected).Within(1e-10));

	[TestCase(145, 100, 100, 79, 95)]
	[TestCase(155, 100, 100, 79, 105)]
	[TestCase(130, 100, 100, 40, 80)]
	[TestCase(170, 100, 100, 40, 120)]
	public void ResizeThatReachesMidpointStaysCenteredOnExpansion(
		double center, double offset, double height, double smallerHeight,
		double expectedExpandedOffset)
	{
		double smallerOffset = PatternPlaybackFollowScroll.ResizeOffset(
			center, offset, height, smallerHeight, 500);
		Assert.That(center - smallerOffset, Is.EqualTo(smallerHeight / 2).Within(1e-10));
		double expandedOffset = PatternPlaybackFollowScroll.ResizeOffset(
			center, smallerOffset, smallerHeight, height, 500);
		Assert.That(expandedOffset, Is.EqualTo(expectedExpandedOffset).Within(1e-10));
		Assert.That(center - expandedOffset, Is.EqualTo(height / 2).Within(1e-10));
	}

	[TestCase(125)]
	[TestCase(175)]
	[TestCase(150)]
	public void ResizeWithoutCenterCrossingOrClampingIsReversible(double center)
	{
		double smallerOffset = PatternPlaybackFollowScroll.ResizeOffset(
			center, 100, 100, 80, 500);
		double restored = PatternPlaybackFollowScroll.ResizeOffset(
			center, smallerOffset, 80, 100, 500);
		Assert.That(restored, Is.EqualTo(100).Within(1e-10));
	}

	[Test]
	public void InvalidFollowGeometryRetainsCurrentOffset()
	{
		Assert.That(PatternPlaybackFollowScroll.FollowOffset(new(double.NaN, 120),
			100, 75, 100, 500), Is.EqualTo(75));
		Assert.That(PatternPlaybackFollowScroll.FollowOffset(new(100, 120),
			100, 75, 0, 500), Is.EqualTo(75));
	}

	[Test]
	public void UnmeasuredViewportOrBadGeometryDoesNotScroll()
	{
		Assert.That(PatternPlaybackFollowScroll.CenteredOffset(
			50, 0, 500), Is.Zero);
		Assert.That(PatternPlaybackFollowScroll.CenteredOffset(
			double.NaN, 100, 500), Is.Zero);
	}

	[Test]
	public void RepeatedPatternFollowsNearestVisibleOccurrence()
	{
		var candidates = new[] { (0, 70.0), (12, 510.0), (23, 900.0) };
		Assert.That(PatternPlaybackFollowScroll.NearestDisplayRow(
			candidates, viewportCenter: 540), Is.EqualTo(12));
		Assert.That(PatternPlaybackFollowScroll.NearestDisplayRow(
			candidates, viewportCenter: 100), Is.EqualTo(0));
	}

	[Test]
	public void EmptyPlaybackMappingMustNotMoveViewport()
		=> Assert.That(
			PatternPlaybackFollowScroll.NearestDisplayRow(
				System.Array.Empty<(int, double)>(), 300),
			Is.Null);

	[Test]
	public void SequenceOccurrenceMappingDoesNotJumpToRepeatedOtherOrder()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(
				workspace, "Recurring", rowCount: 5);
		DataSequenceDefinition sequence =
			SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, startRow: 2));
		PatternEditorContext context = PatternEditorContext.ForSequence(
			workspace.Document, sequence, initialEntryIndex: 0);

		int[] mapped = context.FindPlaybackDisplayRows(
			pattern.Id, patternRow: 3, sequence.Id, sequenceEntryIndex: 1)
			.ToArray();
		Assert.That(mapped, Is.EqualTo(new[] { 6 }));
	}
}
