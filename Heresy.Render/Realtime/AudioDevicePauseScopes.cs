using System;
using System.Threading;

namespace Heresy.Render.Realtime;

/// <summary>
/// Owns physical consumption state, distinct from the requested running
/// state. A scope is bound to a source generation; an explicit source
/// replacement or stop invalidates it. Natural retirement does not.
/// All device transitions are synchronous and serialized here, without
/// holding a source-control lock or waiting for the PCM producer.
/// </summary>
public sealed class AudioDevicePauseScopes(Action pause, Action resume) : IAudioOutputActivity
{
	private readonly object _gate = new();
	private bool _requested, _running, _closed;
	private long _generation;
	private int _scopes;

	public bool IsRunning { get { lock (_gate) return _running; } }
	public bool IsActive => Volatile.Read(ref _running);
	public event EventHandler? IsActiveChanged;
	public bool IsRequested { get { lock (_gate) return _requested; } }
	public long Generation { get { lock (_gate) return _generation; } }

	public bool IsCurrent(long generation)
	{
		lock (_gate) return !_closed && _requested && generation == _generation;
	}

	public void Start()
	{
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_closed, this);
			if (_requested) return;
			if (!_running)
			{
				resume();
				_requested = true;
				SetRunning(true);
			}
			else _requested = true;
		}
	}

	public void Stop()
	{
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_closed, this);
			Invalidate();
			_requested = false;
			if (_running)
			{
				pause();
				SetRunning(false);
			}
		}
	}

	/// <summary>Explicit cancellation/replacement. If temporarily paused,
	/// leave the device stopped; only an explicit new Start may resume it.
	/// Normal running detach still retains the usual silent idle interval.</summary>
	public void InvalidateForSourceChange()
	{
		lock (_gate)
		{
			if (_scopes != 0) _requested = false;
			Invalidate();
		}
	}

	public IDisposable? TryPause(long generation, Func<bool> eligible)
	{
		lock (_gate)
		{
			if (_closed || !_requested || generation != _generation || !eligible())
				return null;
			bool first = _scopes == 0 && _running;
			if (first) pause();
			_scopes++;
			if (first) SetRunning(false);
			return new Scope(this, generation);
		}
	}

	/// <summary>Quiesce scope ownership before the caller destroys the
	/// device. The owning session handles the physical teardown.</summary>
	public void Close()
	{
		lock (_gate)
		{
			_closed = true;
			_requested = false;
			Invalidate();
			SetRunning(false);
		}
	}

	// Called only under the physical state gate and after successful native
	// transitions. Observer failure must not corrupt ownership or stop audio.
	private void SetRunning(bool running)
	{
		if (_running == running) return;
		Volatile.Write(ref _running, running);
		try { IsActiveChanged?.Invoke(this, EventArgs.Empty); }
		catch (Exception error)
		{
			Console.Error.WriteLine("Audio activity observer failed: " + error.Message);
		}
	}

	private void Invalidate()
	{
		_generation++;
		_scopes = 0;
	}

	private void Release(long generation)
	{
		lock (_gate)
		{
			if (_closed || generation != _generation || _scopes == 0) return;
			if (--_scopes != 0 || !_requested || _running) return;
			try
			{
				resume();
				SetRunning(true);
			}
			catch
			{
				_requested = false;
				throw;
			}
		}
	}

	private sealed class Scope(AudioDevicePauseScopes owner, long generation) : IDisposable
	{
		private int _released;
		public void Dispose()
		{
			if (Interlocked.Exchange(ref _released, 1) == 0)
				owner.Release(generation);
		}
	}
}
