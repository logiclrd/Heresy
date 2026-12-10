using System;
using System.Collections.Generic;

using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class AudioDevicePauseScopesTests
{
	[Test]
	public void NestedScopesResumeOnlyOnLastDisposalAndDoNotChangeRequestedState()
	{
		var device = new FakeDevice();
		var state = device.State;
		state.Start();
		long generation = state.Generation;
		using var first = state.TryPause(generation, () => true)!;
		using var second = state.TryPause(generation, () => true)!;
		Assert.That(state.IsRunning, Is.False);
		Assert.That(state.IsRequested, Is.True);
		Assert.That(state.IsCurrent(generation), Is.True,
			"Queue refill must remain eligible while consumption is paused.");
		Assert.That(device.Pauses, Is.EqualTo(1));
		state.Start(); // requested already; must not bypass the scopes
		first.Dispose();
		first.Dispose();
		Assert.That(state.IsRunning, Is.False);
		Assert.That(device.Resumes, Is.EqualTo(1));
		second.Dispose();
		Assert.That(state.IsRunning, Is.True);
		Assert.That(device.Resumes, Is.EqualTo(2));
	}

	[Test]
	public void ExceptionUnwindingReleasesPause()
	{
		var device = new FakeDevice();
		var state = device.State;
		state.Start();
		Assert.Throws<InvalidOperationException>(() =>
		{
			using var scope = state.TryPause(state.Generation, () => true);
			Assert.That(scope, Is.Not.Null);
			throw new InvalidOperationException("Editor construction failed.");
		});
		Assert.That(state.IsRunning, Is.True);
		Assert.That(device.Resumes, Is.EqualTo(2));
	}

	[Test]
	public void ExplicitDetachInvalidatesOldScopeAndOnlyNewStartCanResume()
	{
		var device = new FakeDevice();
		var state = device.State;
		state.Start();
		long oldGeneration = state.Generation;
		using var old = state.TryPause(oldGeneration, () => true)!;
		state.InvalidateForSourceChange(); // explicit F8/replacement while paused
		Assert.That(state.IsRequested, Is.False);
		Assert.That(state.IsRunning, Is.False);
		Assert.That(state.IsCurrent(oldGeneration), Is.False);
		Assert.That(state.TryPause(oldGeneration, () => true), Is.Null);
		state.Start();
		using var current = state.TryPause(state.Generation, () => true)!;
		old.Dispose();
		Assert.That(state.IsRunning, Is.False);
		Assert.That(device.Resumes, Is.EqualTo(2));
		current.Dispose();
		Assert.That(state.IsRunning, Is.True);
		Assert.That(device.Resumes, Is.EqualTo(3));
	}

	[Test]
	public void ExplicitRunningDetachPreservesExistingIdleConsumptionPolicy()
	{
		var device = new FakeDevice();
		var state = device.State;
		state.Start();
		long generation = state.Generation;
		state.InvalidateForSourceChange();
		Assert.That(state.IsRequested, Is.True);
		Assert.That(state.IsRunning, Is.True);
		Assert.That(state.IsCurrent(generation), Is.False);
		Assert.That(device.Pauses, Is.Zero);
	}

	[Test]
	public void IneligibleOrInactiveReservationCannotPauseOrLaterStartDevice()
	{
		var device = new FakeDevice();
		var state = device.State;
		Assert.That(state.TryPause(state.Generation, () => true), Is.Null);
		state.Start();
		Assert.That(state.TryPause(state.Generation, () => false), Is.Null);
		using var scope = state.TryPause(state.Generation, () => true)!;
		state.Stop();
		scope.Dispose();
		Assert.That(state.IsRunning, Is.False);
		Assert.That(state.IsRequested, Is.False);
		Assert.That(device.Resumes, Is.EqualTo(1));
	}

	[Test]
	public void ClosingSessionRevokesAllPauseScopesBeforeNativeTeardown()
	{
		var device = new FakeDevice();
		var state = device.State;
		state.Start();
		using var scope = state.TryPause(state.Generation, () => true)!;
		state.Close();
		scope.Dispose();
		Assert.That(state.IsRunning, Is.False);
		Assert.That(state.TryPause(state.Generation, () => true), Is.Null);
		Assert.That(device.Resumes, Is.EqualTo(1));
	}

	[Test]
	public void FailedPauseDoesNotAcquireScopeAndFailedResumeDoesNotClaimRunning()
	{
		var device = new FakeDevice();
		var state = device.State;
		state.Start();
		device.FailPause = true;
		Assert.Throws<InvalidOperationException>(() => state.TryPause(state.Generation, () => true));
		Assert.That(state.IsRunning, Is.True);
		device.FailPause = false;
		using var scope = state.TryPause(state.Generation, () => true)!;
		device.FailResume = true;
		Assert.Throws<InvalidOperationException>(scope.Dispose);
		Assert.That(state.IsRunning, Is.False);
		Assert.That(state.IsRequested, Is.False);
		Assert.DoesNotThrow(scope.Dispose);
	}

	[Test]
	public void ActivityNotificationsReflectOnlySuccessfulPhysicalTransitions()
	{
		var device = new FakeDevice();
		var state = device.State;
		List<bool> changes = [];
		state.IsActiveChanged += (_, _) => changes.Add(state.IsActive);
		Assert.That(state.IsActive, Is.False);
		state.Start();
		state.Start();
		device.FailPause = true;
		Assert.Throws<InvalidOperationException>(() => state.TryPause(state.Generation, () => true));
		Assert.That(state.IsActive, Is.True);
		device.FailPause = false;
		using var first = state.TryPause(state.Generation, () => true)!;
		using var second = state.TryPause(state.Generation, () => true)!;
		Assert.That(state.IsActive, Is.False);
		first.Dispose();
		state.Start();
		second.Dispose();
		Assert.That(state.IsActive, Is.True);
		state.Stop();
		state.Stop();
		device.FailResume = true;
		Assert.Throws<InvalidOperationException>(state.Start);
		device.FailResume = false;
		state.Start();
		state.Close();
		state.Close();
		Assert.That(changes, Is.EqualTo(new[] { true, false, true, false, true, false }));
	}

	private sealed class FakeDevice
	{
		public FakeDevice() => State = new AudioDevicePauseScopes(
			() =>
			{
				if (FailPause) throw new InvalidOperationException("pause");
				Pauses++;
			},
			() =>
			{
				if (FailResume) throw new InvalidOperationException("resume");
				Resumes++;
			});
		public AudioDevicePauseScopes State { get; }
		public bool FailPause { get; set; }
		public bool FailResume { get; set; }
		public int Pauses { get; private set; }
		public int Resumes { get; private set; }
	}
}
