using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;

using Heresy.Render.Realtime;

using SdlApi = SDL3.SDL;

namespace Heresy.Render.SDL;

internal sealed class SdlAudioOutputSession
	: IIdleAudioOutputSession, IAudioOutputUnderrunCounter, IElasticAudioOutputSession, IPlaybackSourceRetirementSession, IObservableAudioOutputSession, IAttachedIdleAudioOutputSession, IAudioPresentationClockSession
{
	private readonly object _gate = new();
	private readonly BufferedAudioOutputSource _source;
	private readonly Action<SdlAudioOutputSession> _onDisposed;
	private readonly SdlApi.AudioStreamCallback? _callback;
	private readonly SdlNativePcmDestination? _push;
	private readonly bool _elasticEnabled;
	private readonly AudioOutputWaveformCapture? _waveformCapture;
	private readonly AudioOutputWaveformCapture.Session? _captureSession;
	private readonly AudioDeviceQualificationCsvRecorder? _qualificationRecorder;
	private readonly AudioOutputIdleClock _idleClock;
	private Action? _idleThresholdReached;
	private long _callbackCount;
	private long _callbackRequestedFrames;
	private long _callbackPeakRequestedFrames;
	private long _callbackPeakTicks;
	private long _callbackOverNominal;

	private IntPtr _stream;
	private Exception? _fault;
	private readonly AudioDevicePauseScopes _device;
	private volatile bool _switchingSource;
	private long _sourceGeneration;
	private volatile bool _disposed;

	public SdlAudioOutputSession(
		AudioOutputFormat format,
		IAudioOutputSource source,
		Action<SdlAudioOutputSession> onDisposed,
		AudioOutputWaveformCapture? waveformCapture = null)
	{
		Format = format;
		_device = new AudioDevicePauseScopes(PauseDevice, ResumeDevice);
		_device.IsActiveChanged += (_, _) => IsActiveChanged?.Invoke(this, EventArgs.Empty);
		_idleClock = new AudioOutputIdleClock(format.SampleRate);
		ArgumentNullException.ThrowIfNull(source);
		_onDisposed =
			onDisposed
				?? throw new ArgumentNullException(nameof(onDisposed));
		var options = NativeQueueDeliveryOptions.Parse(
			Environment.GetEnvironmentVariable("HERESY_SDL_PUSH"),
			Environment.GetEnvironmentVariable("HERESY_SDL_ELASTIC"),
			Environment.GetEnvironmentVariable("HERESY_SDL_PUSH_MS"),
			Environment.GetEnvironmentVariable("HERESY_SDL_FADE_MS"));
		bool push = options.Push;
		_elasticEnabled = options.Elastic;
		if (push && source is BufferedAudioOutputSource)
			throw new ArgumentException("Push delivery requires an unbuffered source.", nameof(source));
		int targetFrames = push ? options.QueueFrames(format.SampleRate) : 2048;
		int fadeFrames = push ? options.FadeFrames(format.SampleRate) : 0;
		_callback = push ? null : FeedAudio;

		SdlApi.AudioSpec spec =
			new()
			{
				Channels = format.ChannelCount,
				Format =
					BitConverter.IsLittleEndian
						? SdlApi.AudioFormat.AudioF32LE
						: SdlApi.AudioFormat.AudioF32BE,
				Freq = format.SampleRate,
			};

		_stream =
			SdlApi.OpenAudioDeviceStream(
				SdlApi.AudioDeviceDefaultPlayback,
				in spec,
				_callback,
				IntPtr.Zero);
		if (_stream == IntPtr.Zero)
		{
			throw new InvalidOperationException(
				$"SDL could not open the default playback device: {SdlApi.GetError()}");
		}

		// The SDL callback never calls a sequencer or renderer. A dedicated
		// worker owns the source and publishes bounded interleaved PCM.
		// Qualification CSV is strictly opt-in. Enable producer timestamps
		// only for these manual device runs, never for normal playback.
		string? csvPath = Environment.GetEnvironmentVariable(push
			? "HERESY_SDL_PUSH_CSV" : AudioDeviceQualificationCsvRecorder.EnvironmentVariable);
		bool qualify = !string.IsNullOrWhiteSpace(csvPath);
		_waveformCapture = waveformCapture;
		_captureSession = waveformCapture?.BeginSession(format);
		try
		{
			if (push)
				_push = new SdlNativePcmDestination(_stream, format, _idleClock,
					() => Volatile.Read(ref _idleThresholdReached)?.Invoke(),
					_waveformCapture, _captureSession, targetFrames, qualify);
			_source = source as BufferedAudioOutputSource
				?? new BufferedAudioOutputSource(source, capacityFrames: targetFrames,
					blockFrames: Math.Min(256, targetFrames),
					profileProducerRender: qualify, destination: _push,
					transitionFadeFrames: fadeFrames,
					retirementReady: push ? () => Volatile.Read(ref _idleThresholdReached)?.Invoke() : null,
					initialPullConsumptionRunning: false);
		}
		catch
		{
			if (_captureSession is { } failedCapture)
				_waveformCapture!.EndSession(failedCapture);
			SdlApi.DestroyAudioStream(_stream);
			_stream = IntPtr.Zero;
			throw;
		}
		if (qualify)
		{
			try
			{
				_qualificationRecorder = new AudioDeviceQualificationCsvRecorder(
					csvPath!, _source, ObserveCallbacks, () => Fault,
					pushSnapshot: _push is { } destination ? destination.ObserveDiagnostics : null);
			}
			catch (Exception error) when (error is System.IO.IOException
				or UnauthorizedAccessException or ArgumentException
				or NotSupportedException)
			{
				Console.Error.WriteLine(
					$"C5(e) CSV recording could not start: {error.Message}");
			}
		}

	}

	public bool OwnsPlaybackSources => _push is not null;
	public void DrainRetiredSources() => _source.DrainRetiredSources();
	public AudioOutputFormat Format { get; }

	public bool IsRunning => _device.IsRunning;
	public bool IsActive => _device.IsActive;
	public event EventHandler? IsActiveChanged;

	public IAudioBufferReservation? ReserveBuffer(int milliseconds)
	{
		if (!_elasticEnabled || _push is null || milliseconds is < 20 or > 2000) return null;
		long generation = _device.Generation;
		long sourceGeneration = Interlocked.Read(ref _sourceGeneration);
		int frames = checked((int)(((long)Format.SampleRate * milliseconds + 999) / 1000));
		var reserve = _source.ReserveFrames(frames,
			() => !_disposed && !_switchingSource && _device.IsCurrent(generation)
				&& Interlocked.Read(ref _sourceGeneration) == sourceGeneration
				&& _push.HasAudioToProtect && Fault is null);
		return reserve is null ? null : new DeviceReservation(reserve, _device, generation);
	}

	private sealed class DeviceReservation(IAudioBufferReservation reserve,
		AudioDevicePauseScopes device, long generation) : IAudioBufferReservation
	{
		public bool IsActive => reserve.IsActive;
		public System.Threading.Tasks.Task<bool> WaitUntilFilledAsync(TimeSpan timeout,
			CancellationToken cancellation = default)
			=> reserve.WaitUntilFilledAsync(timeout, cancellation);
		public IDisposable? PauseScope()
			=> device.TryPause(generation, () => reserve.IsActive);
		public void Dispose() => reserve.Dispose();
	}

	public long UnderrunCount => _source.UnderrunCount;
	public bool SupportsAttachedIdle => _push is not null;
	public bool IsIdlePauseDue => _idleClock.IsPauseDue
		&& (_push is null || (!_source.HasPendingInputWake && !_push.HasAudioToProtect));

	public void NotifyInput()
	{
		if (_push is null) return;
		lock (_gate)
		{
			ThrowIfDisposed();
			_source.NotifyInput();
			// Start respects an outstanding physical pause scope and does
			// not recreate the device or replace the logical source.
			if (!_device.IsRequested) Start();
		}
	}
	public Action? IdleThresholdReached { set => Volatile.Write(ref _idleThresholdReached, value); }

	public Exception? Fault =>
		Volatile.Read(ref _fault) ?? _source.RenderingFault;

	public void ReplaceSource(IAudioOutputSource? source, bool preserveBufferedAudio = false)
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			_switchingSource = true;
			try
			{
				// Revoke the old logical reservation on an explicit transition.
				// Native physical pause ownership survives until release so
				// committed audio can drain; legacy pull keeps its old policy.
				if (!preserveBufferedAudio)
				{
					Interlocked.Increment(ref _sourceGeneration);
					// Push scopes own physical consumption, not the song:
					// F8 must let committed PCM and the retiring fade drain
					// on scope release, without reviving logical playback.
					if (_push is null) _device.InvalidateForSourceChange();
				}
				_source.ReplaceSource(source, preserveBufferedAudio);
			}
			finally { _switchingSource = false; }
		}
	}

	public void Start()
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			if (_device.IsRequested)
				return;

			// The control worker may prefill on an ordinary cold start.
			// Scope disposal does NOT repeat this wait: it resumes with
			// whatever PCM the bounded UI refill has already accumulated.
			if (_push is not null)
			{
				SpinWait.SpinUntil(() => _source.BufferedFrames >=
					_source.CapacityFrames - _source.RenderBlockFrames + 1
					|| Fault is not null, TimeSpan.FromMilliseconds(250));
				if (Fault is { } fault)
					throw new InvalidOperationException("Push audio prefill failed.", fault);
			}
			_device.Start();
		}
	}

	public void Stop()
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			_device.Stop();
		}
	}

	public AudioPresentationPosition LookupPresentation(IAudioOutputSource source, long timestamp)
		=> _disposed || _switchingSource || Fault is not null
			? default : _source.LookupPresentation(source, timestamp);
	public AudioPresentationPosition LookupLatestPresentation(IAudioOutputSource source)
		=> _disposed || _switchingSource || Fault is not null
			? default : _source.LookupLatestPresentation(source);


	private void PauseDevice()
	{
		_source.BeginConsumptionChange();
		bool succeeded = false;
		try
		{
			if (!SdlApi.PauseAudioStreamDevice(_stream))
			{
				var error = new InvalidOperationException(
					$"SDL could not pause audio playback: {SdlApi.GetError()}");
				SetFault(error);
				throw error;
			}
			_push?.SetRunning(false);
			succeeded = true;
		}
		finally { _source.EndConsumptionChange(running: !succeeded); }
	}

	private void ResumeDevice()
	{
		_source.BeginConsumptionChange();
		bool succeeded = false;
		try
		{
			if (!SdlApi.ResumeAudioStreamDevice(_stream))
			{
				var error = new InvalidOperationException(
					$"SDL could not resume audio playback: {SdlApi.GetError()}");
				SetFault(error);
				throw error;
			}
			_push?.SetRunning(true);
			succeeded = true;
		}
		finally { _source.EndConsumptionChange(running: succeeded); }
	}

	public void Dispose()
	{
		IntPtr stream;
		lock (_gate)
		{
			if (_disposed)
				return;

			_disposed = true;
			_device.Close();
			stream = _stream;
			_stream = IntPtr.Zero;
		}

		// Pull requires SDL's callback to quiesce before the producer is
		// retired; push requires the opposite ordering (producer owns SDL calls).
		if (_push is null && stream != IntPtr.Zero)
			SdlApi.DestroyAudioStream(stream);
		_qualificationRecorder?.Dispose();
		try { _source.Dispose(); }
		finally
		{
			if (_push is not null && stream != IntPtr.Zero)
				SdlApi.DestroyAudioStream(stream);
			if (_captureSession is { } capture)
				_waveformCapture!.EndSession(capture);
		}

		_onDisposed(this);
		GC.SuppressFinalize(this);
	}

	private void FeedAudio(
		IntPtr userdata,
		IntPtr audioStream,
		int additionalAmount,
		int totalAmount)
	{
		_ = userdata;
		_ = totalAmount;

		if (additionalAmount <= 0)
			return;

		// A few atomic counters and timestamps are enabled only in the
		// C5(e) opt-in mode. Never log, allocate, or invoke UI here.
		bool profile = _qualificationRecorder is not null;
		long began = profile ? Stopwatch.GetTimestamp() : 0;
		int requestedFrames = 0;
		try
		{
			int bytesPerFrame =
				checked(
					Format.ChannelCount
						* sizeof(float));
			int frameCount =
				checked(
					(additionalAmount
						+ bytesPerFrame
						- 1)
					/ bytesPerFrame);
			requestedFrames = frameCount;
			if (_idleClock.ObserveRequest(frameCount, _source.HasAttachedSource))
			{
				Volatile.Read(ref _idleThresholdReached)?.Invoke();
			}
			int sampleCount =
				checked(
					frameCount
						* Format.ChannelCount);
			int byteCount =
				checked(
					sampleCount
						* sizeof(float));

			float[] samples =
				ArrayPool<float>.Shared.Rent(sampleCount);
			byte[] bytes =
				ArrayPool<byte>.Shared.Rent(byteCount);
			try
			{
				Span<float> destination =
					samples.AsSpan(
						0,
						sampleCount);

				if (Fault is null)
				RenderOrSilence(destination, frameCount);
				else
					destination.Clear();

				Buffer.BlockCopy(
					samples,
					0,
					bytes,
					0,
					byteCount);

				if (!SdlApi.PutAudioStreamData(
						audioStream,
						bytes,
						byteCount))
				{
					SetFault(
						new InvalidOperationException(
							$"SDL could not queue audio data: {SdlApi.GetError()}"));
				}
				else if (_captureSession is { } capture)
				{
					// This is the actual post-mix/filter/underrun-pad PCM that
					// SDL accepted, not an earlier synthesized source buffer.
					_waveformCapture!.Publish(capture, destination);
				}
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(bytes);
				ArrayPool<float>.Shared.Return(samples);
			}
		}
		catch (Exception ex)
		{
			SetFault(ex);
		}
		finally
		{
			if (profile)
				RecordCallback(requestedFrames,
					Stopwatch.GetTimestamp() - began);
		}
	}

	private AudioDeviceCallbackObservation ObserveCallbacks() => new(
		Interlocked.Read(ref _callbackCount),
		Interlocked.Read(ref _callbackRequestedFrames),
		Interlocked.Read(ref _callbackPeakRequestedFrames),
		Interlocked.Read(ref _callbackPeakTicks),
		Interlocked.Read(ref _callbackOverNominal));

	private void RecordCallback(int frames, long elapsedTicks)
	{
		Interlocked.Increment(ref _callbackCount);
		Interlocked.Add(ref _callbackRequestedFrames, frames);
		UpdateMaximum(ref _callbackPeakRequestedFrames, frames);
		UpdateMaximum(ref _callbackPeakTicks, elapsedTicks);
		if (frames > 0 && (double)elapsedTicks / Stopwatch.Frequency
			> (double)frames / Format.SampleRate)
			Interlocked.Increment(ref _callbackOverNominal);
	}

	private static void UpdateMaximum(ref long target, long measured)
	{
		long prior;
		while ((prior = Interlocked.Read(ref target)) < measured
			&& Interlocked.CompareExchange(
				ref target, measured, prior) != prior)
		{
		}
	}

	private void RenderOrSilence(
		Span<float> destination,
		int frameCount)
	{
		try
		{
			_source.Render(
				frameCount,
				destination);
		}
		catch (Exception ex)
		{
			destination.Clear();
			SetFault(ex);
		}
	}

	private void SetFault(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);
		Interlocked.CompareExchange(
			ref _fault,
			exception,
			null);
	}

	private void ThrowIfDisposed()
	{
		if (_disposed)
			throw new ObjectDisposedException(nameof(SdlAudioOutputSession));
	}
}
