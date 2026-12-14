using System;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Platform;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class LinuxPortalParentLeaseTests
{
	private sealed class Export : IAsyncDisposable
	{
		public int Disposals;
		public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public ValueTask DisposeAsync()
		{
			Interlocked.Increment(ref Disposals);
			Released.TrySetResult();
			return ValueTask.CompletedTask;
		}
	}

	[Test]
	public void ReferencedAvaloniaWaylandAssemblyHasExpectedExportContract()
	{
		var assembly = typeof(Avalonia.AvaloniaWaylandPlatformExtensions).Assembly;
		Type? backend = assembly.GetType("Avalonia.Wayland.WindowImpl", throwOnError: false);
		Assert.That(backend, Is.Not.Null);
		Assert.That(LinuxPortalParentLease.SupportsWaylandExport(backend!), Is.True);
		Assert.That(LinuxPortalParentLease.SupportsWaylandExport(typeof(object)), Is.False);
	}

	[Test]
	public void OnlyRealXidIsAcceptedAsAnX11Parent()
	{
		Assert.That(LinuxPortalParentLease.X11Parent(new PlatformHandle(new IntPtr(0x1234), "XID")),
			Is.EqualTo("x11:1234"));
		Assert.That(LinuxPortalParentLease.X11Parent(new PlatformHandle(IntPtr.Zero, "XID")), Is.Null);
		Assert.That(LinuxPortalParentLease.X11Parent(new PlatformHandle(new IntPtr(0x1234), "wl_surface")), Is.Null);
		Assert.That(LinuxPortalParentLease.X11Parent(null), Is.Null);
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task WaylandExportRemainsAliveUntilPickerCompletes(bool failure)
	{
		var export = new Export();
		var lease = await LinuxPortalParentLease.WrapWaylandAsync(export, () => "wayland:opaque-handle");
		Assert.That(lease, Is.Not.Null);
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var response = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
		var pick = LinuxPortalParentLease.UseAsync(() => Task.FromResult(lease), parent =>
		{
			Assert.That(parent, Is.EqualTo("wayland:opaque-handle"));
			entered.SetResult();
			return response.Task;
		}, CancellationToken.None);
		await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.That(export.Disposals, Is.Zero);
		if (failure)
		{
			response.SetException(new InvalidOperationException("Portal failed."));
			Assert.ThrowsAsync<InvalidOperationException>(async () => await pick);
		}
		else
		{
			response.SetResult(1);
			Assert.That(await pick, Is.EqualTo(1));
		}
		Assert.That(export.Disposals, Is.EqualTo(1));
		await lease!.DisposeAsync();
		Assert.That(export.Disposals, Is.EqualTo(1));
	}

	[TestCase(null)]
	[TestCase("")]
	[TestCase("x11:1234")]
	[TestCase("wayland:")]
	[TestCase("wayland: ")]
	public async Task InvalidHandleReleasesExportAndDoesNotAuthorizeUnparentedPicker(string? handle)
	{
		var export = new Export();
		Assert.That(await LinuxPortalParentLease.WrapWaylandAsync(export, () => handle), Is.Null);
		Assert.That(export.Disposals, Is.EqualTo(1));
		Assert.ThrowsAsync<NotSupportedException>(async () =>
			await LinuxPortalParentLease.UseAsync<int>(() => Task.FromResult<LinuxPortalParentLease?>(null),
				_ => throw new AssertionException("An unparented portal must not open."), CancellationToken.None));
	}

	[Test]
	public void HandleReadFailureReleasesExport()
	{
		var export = new Export();
		Assert.ThrowsAsync<InvalidOperationException>(async () =>
			await LinuxPortalParentLease.WrapWaylandAsync(export, () => throw new InvalidOperationException("Read failed.")));
		Assert.That(export.Disposals, Is.EqualTo(1));
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task AbandonedAcquisitionDisposesLateExport(bool cancel)
	{
		var export = new Export();
		var pending = new TaskCompletionSource<LinuxPortalParentLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var cancellation = new CancellationTokenSource();
		var acquisition = LinuxPortalParentLease.AwaitAcquisitionAsync(pending.Task,
			cancel ? TimeSpan.FromSeconds(5) : TimeSpan.Zero, cancellation.Token);
		if (cancel)
		{
			cancellation.Cancel();
			Assert.CatchAsync<OperationCanceledException>(async () => await acquisition);
		}
		else
			Assert.ThrowsAsync<TimeoutException>(async () => await acquisition);
		pending.SetResult(new LinuxPortalParentLease("wayland:late", export));
		await export.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.That(export.Disposals, Is.EqualTo(1));
	}

	[Test]
	public async Task OwnerCancellationBeforeShowReleasesAcquiredParent()
	{
		var export = new Export();
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.CatchAsync<OperationCanceledException>(async () =>
			await LinuxPortalParentLease.UseAsync<int>(
				() => Task.FromResult<LinuxPortalParentLease?>(new("wayland:parent", export)),
				_ => throw new AssertionException("Closed owner must not open a portal."), cancellation.Token));
		Assert.That(export.Disposals, Is.EqualTo(1));
	}
}
