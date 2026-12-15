using System;
using System.Runtime.InteropServices;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MacNativeBlockTests
{
	[Test]
	public void CopiedCompletionBlockRetainsTokenAndCallbackOnMacOS()
	{
		if (!OperatingSystem.IsMacOS())
		{
			Assert.Ignore("Requires the macOS Blocks runtime.");
			return;
		}

		Assert.That(Marshal.SizeOf<MacOpenPanelInterop.BlockLiteral>(), Is.EqualTo(40));
		Assert.That(Marshal.OffsetOf<MacOpenPanelInterop.BlockLiteral>("Token").ToInt64(), Is.EqualTo(32));
		nint calledBlock = 0, calledResponse = 0;
		MacOpenPanelInterop.BlockInvoke callback = (block, response) =>
		{
			calledBlock = block;
			calledResponse = response;
		};
		nint copy = MacOpenPanelInterop.CreateCompletionBlock((nint)12345, callback);
		try
		{
			var literal = Marshal.PtrToStructure<MacOpenPanelInterop.BlockLiteral>(copy);
			Assert.That(literal.Token, Is.EqualTo((nint)12345));
			Assert.That(literal.Invoke, Is.Not.EqualTo(IntPtr.Zero));
			var invoke = Marshal.GetDelegateForFunctionPointer<MacOpenPanelInterop.BlockInvoke>(literal.Invoke);
			invoke(copy, (nint)1);
			Assert.That(calledBlock, Is.EqualTo(copy));
			Assert.That(calledResponse, Is.EqualTo((nint)1));
		}
		finally
		{
			MacOpenPanelInterop.ReleaseBlock(copy);
			GC.KeepAlive(callback);
		}
	}
}
