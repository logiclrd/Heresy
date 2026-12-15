using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Platform;

namespace Heresy.UserInterface.Dialogs;

/// <summary>A parent identifier and the resource that keeps it valid for
/// the entire portal request. X11 needs no resource; Wayland needs a
/// compositor-issued xdg-foreign export on the owning client's connection.</summary>
internal sealed class LinuxPortalParentLease : IAsyncDisposable
{
	private static readonly TimeSpan ExportTimeout = TimeSpan.FromSeconds(5);
	private IAsyncDisposable? _export;
	internal string Handle { get; }

	internal LinuxPortalParentLease(string handle, IAsyncDisposable? export = null)
	{
		Handle = handle;
		_export = export;
	}

	public ValueTask DisposeAsync()
		=> Interlocked.Exchange(ref _export, null)?.DisposeAsync() ?? default;

	internal static bool CanAcquire(Window owner)
		=> X11Parent(owner.TryGetPlatformHandle()) is not null || IsWaylandBackend(owner.PlatformImpl);

	internal static string? X11Parent(IPlatformHandle? handle)
		=> handle is not null && handle.Handle != IntPtr.Zero
			&& string.Equals(handle.HandleDescriptor, "XID", StringComparison.Ordinal)
			? $"x11:{handle.Handle.ToInt64():X}" : null;

	private static bool IsWaylandBackend(object? backend)
		=> backend is not null && IsWaylandType(backend.GetType());

	private static bool IsWaylandType(Type type)
		=> type.FullName == "Avalonia.Wayland.WindowImpl"
			&& type.Assembly.GetName().Name == "Avalonia.Wayland";

	internal static Task<LinuxPortalParentLease?> AcquireAsync(Window owner, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (X11Parent(owner.TryGetPlatformHandle()) is string x11)
			return Task.FromResult<LinuxPortalParentLease?>(new(x11));

		var backend = owner.PlatformImpl;
		if (backend is null || BindWayland(backend.GetType()) is not { } accessor)
			return Task.FromResult<LinuxPortalParentLease?>(null);

		// Invoke on Avalonia's UI thread; let Avalonia do the worker
		// dispatch and hold the export. Preserve the UI context through
		// awaiting and disposal. Reflection is never used in playback.
		return AwaitAcquisitionAsync(AcquireReflectedAsync(backend, accessor.Acquire, accessor.Result, accessor.Handle),
			ExportTimeout, cancellationToken);
	}

	private sealed record WaylandAccessor(MethodInfo Acquire, PropertyInfo Result, PropertyInfo Handle);

	// Exercise the same contract check against the actual referenced
	// Wayland assembly in headless tests; no compositor is needed.
	internal static bool SupportsWaylandExport(Type backendType) => BindWayland(backendType) is not null;

	private static WaylandAccessor? BindWayland(Type type)
	{
		// Avalonia 12.1.5 has a working export/lease facility, but no
		// public API for callers of other portals. This is the sole
		// version-sensitive boundary. Do not access the surface proxy,
		// worker, event queue or Wayland connection directly.
		if (!IsWaylandType(type))
			return null;
		MethodInfo? acquire = type.GetMethod("AcquirePortalParentLeaseAsync",
			BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
			types: Type.EmptyTypes, modifiers: null);
		if (acquire is null)
			return null;
		Type returnType = acquire.ReturnType;
		if (!returnType.IsGenericType || returnType.GetGenericTypeDefinition() != typeof(Task<>))
			return null;

		Type leaseType = returnType.GetGenericArguments()[0];
		if (leaseType.FullName != "Avalonia.FreeDesktop.IPortalParentLease"
			|| leaseType.Assembly.GetName().Name != "Avalonia.FreeDesktop"
			|| !typeof(IAsyncDisposable).IsAssignableFrom(leaseType))
			return null;
		PropertyInfo? handle = leaseType.GetProperty("Handle", BindingFlags.Public | BindingFlags.Instance);
		PropertyInfo? result = returnType.GetProperty("Result", BindingFlags.Public | BindingFlags.Instance);
		if (handle is null || handle.PropertyType != typeof(string) || handle.GetMethod is null
			|| handle.GetIndexParameters().Length != 0 || result is null || result.PropertyType != leaseType)
			return null;
		return new(acquire, result, handle);
	}

	private static async Task<LinuxPortalParentLease?> AcquireReflectedAsync(object backend,
		MethodInfo acquire, PropertyInfo result, PropertyInfo handle)
	{
		try
		{
			if (acquire.Invoke(backend, null) is not Task task)
				return null;
			await task;
			if (result.GetValue(task) is not IAsyncDisposable export)
				return null;
			return await WrapWaylandAsync(export, () => handle.GetValue(export) as string);
		}
		catch (Exception error) when (error is TargetInvocationException or MemberAccessException
			or ArgumentException or InvalidOperationException or NotSupportedException or TypeLoadException)
		{
			throw new InvalidOperationException("Avalonia could not export the Wayland portal parent.", error);
		}
	}

	internal static async Task<LinuxPortalParentLease?> WrapWaylandAsync(IAsyncDisposable export, Func<string?> readHandle)
	{
		bool transferred = false;
		try
		{
			string? value = readHandle();
			const string prefix = "wayland:";
			if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal)
				|| string.IsNullOrWhiteSpace(value[prefix.Length..]) || value.Contains('\0'))
				return null;
			var lease = new LinuxPortalParentLease(value, export);
			transferred = true;
			return lease;
		}
		finally
		{
			if (!transferred)
				await export.DisposeAsync();
		}
	}

	internal static async Task<LinuxPortalParentLease?> AwaitAcquisitionAsync(
		Task<LinuxPortalParentLease?> pending, TimeSpan timeout, CancellationToken cancellationToken)
	{
		try
		{
			return await pending.WaitAsync(timeout, cancellationToken);
		}
		catch (Exception) when (cancellationToken.IsCancellationRequested || !pending.IsCompleted)
		{
			// The Avalonia API does not accept cancellation. If the
			// compositor supplies a late export, release it rather than
			// leaking a parent after we've fallen back or closed.
			_ = ReleaseLateAsync(pending);
			throw;
		}
		catch (TimeoutException)
		{
			// Timeout can race successful completion.
			_ = ReleaseLateAsync(pending);
			throw;
		}
	}

	private static async Task ReleaseLateAsync(Task<LinuxPortalParentLease?> pending)
	{
		try
		{
			await using var lease = await pending;
		}
		catch (Exception error)
		{
			Console.Error.WriteLine($"Late Wayland portal export cleanup: {error.Message}");
		}
	}

	internal static async Task<T> UseAsync<T>(Func<Task<LinuxPortalParentLease?>> acquire,
		Func<string, Task<T>> show, CancellationToken cancellationToken)
	{
		await using var parent = await acquire();
		cancellationToken.ThrowIfCancellationRequested();
		if (parent is null)
			throw new NotSupportedException("No exported parent window is available for the XDG FileChooser portal.");
		Console.Error.WriteLine($"Linux import portal parent: {(parent.Handle.StartsWith("wayland:", StringComparison.Ordinal) ? "Wayland" : "X11")}.");
		return await show(parent.Handle);
	}
}
