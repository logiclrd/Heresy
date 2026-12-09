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
public sealed class AudioDevicePauseScopes(Action pause, Action resume)
{
	private readonly object _gate = new();
	private bool _requested, _running, _closed;
	private long _generation;
	private int _scopes;

	public bool IsRunning { get { lock (_gate) return _running; } }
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
				_running = true;
			}
			_requested = true;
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
				_running = false;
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
			if (_scopes == 0 && _running)
			{
				pause();
				_running = false;
			}
			_scopes++;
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
			_requested = _running = false;
			Invalidate();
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
				_running = true;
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
