using System;
using System.Runtime.InteropServices;
using System.Threading;

using Heresy.Render.Realtime;

using SdlApi = SDL3.SDL;

namespace Heresy.Render.SDL;

/// <summary>Experimental queue-only SDL delivery. All queue operations are
/// serialized on the existing PCM worker. SDL owns consumption and conversion.
/// No native lock is held across managed execution.</summary>
internal sealed class SdlNativePcmDestination : IQueuedPcmDestination
{
	private readonly IntPtr _stream;
	private readonly int _bytesPerFrame;
	private readonly byte[] _bytes;
	private readonly AudioOutputIdleClock _idleClock;
	private readonly Action _idleReached;
	private readonly AudioOutputWaveformCapture? _capture;
	private readonly AudioOutputWaveformCapture.Session? _captureSession;
	private readonly bool _profile;
	private readonly int _deviceRate, _deviceChannels, _devicePeriod;
	private readonly CommittedPcmProtection _protection = new();
	private int _knownQueued;
	private int _running;
	private long _submitted, _consumed, _empty;
	private long _minQueued = long.MaxValue;

	public static int GetTargetFrames(int rate)
	{
		// Intentionally generous for the first physical experiment. At 48 kHz
		// 150 ms covers the 98 ms observed suspension plus normal refill and
		// nominal 1024-frame consumption granularity, not every possible stall.
		string? setting = Environment.GetEnvironmentVariable("HERESY_SDL_PUSH_MS");
		int milliseconds = Environment.GetEnvironmentVariable("HERESY_SDL_ELASTIC") == "1" ? 60 : 150;
		if (!string.IsNullOrEmpty(setting)
			&& (!int.TryParse(setting, out milliseconds) || milliseconds is < 20 or > 2000))
			throw new ArgumentException("HERESY_SDL_PUSH_MS must be an integer from 20 to 2000.");
		return checked((int)(((long)rate * milliseconds + 999) / 1000));
	}

	public SdlNativePcmDestination(IntPtr stream, AudioOutputFormat format,
		AudioOutputIdleClock idleClock, Action idleReached,
		AudioOutputWaveformCapture? capture, AudioOutputWaveformCapture.Session? captureSession,
		int targetFrames, bool profile)
	{
		_stream = stream;
		_bytesPerFrame = checked(format.ChannelCount * sizeof(float));
		_bytes = new byte[checked(Math.Min(256, targetFrames) * _bytesPerFrame)];
		_idleClock = idleClock;
		_idleReached = idleReached;
		_capture = capture;
		_captureSession = captureSession;
		_profile = profile;
		uint device = SdlApi.GetAudioStreamDevice(stream);
		if (device == 0 || !SdlApi.GetAudioDeviceFormat(device, out SdlApi.AudioSpec spec, out int period))
			throw Failure("query the device format");
		_deviceRate = spec.Freq;
		_deviceChannels = spec.Channels;
		_devicePeriod = period;
		Console.Error.WriteLine($"Experimental SDL push: {format.SampleRate} Hz/{format.ChannelCount} ch, "
			+ $"target {targetFrames} source frames; device {_deviceRate} Hz/{_deviceChannels} ch, "
			+ $"period {_devicePeriod} frames.");
	}

	public bool HasAudioToProtect => _protection.HasAudioToProtect;

	public bool IsConsumptionRunning => Volatile.Read(ref _running) != 0;

	// The session calls this only after SDL accepts the physical operation,
	// then wakes the producer before releasing its device-transition gate.
	public void SetRunning(bool running) => Volatile.Write(ref _running, running ? 1 : 0);

	public int ObserveQueuedFrames()
	{
		int bytes = SdlApi.GetAudioStreamQueued(_stream);
		if (bytes < 0) throw Failure("query queued PCM");
		if (bytes % _bytesPerFrame != 0)
			throw new InvalidOperationException("SDL reported a partial source frame.");
		int queued = bytes / _bytesPerFrame;
		int consumed = _knownQueued - queued;
		if (consumed < 0)
			throw new InvalidOperationException("SDL queue grew outside the PCM producer.");
		_knownQueued = queued;
		if (consumed > 0)
		{
			int active = _protection.Consume(consumed);
			if (_profile) Interlocked.Add(ref _consumed, consumed);
			if (_idleClock.ObserveConsumption(consumed, active))
				_idleReached();
		}
		if (_profile && Volatile.Read(ref _running) != 0 && _protection.HasAudioToProtect)
		{
			if (queued == 0) Interlocked.Increment(ref _empty);
			if (queued < Interlocked.Read(ref _minQueued))
				Interlocked.Exchange(ref _minQueued, queued);
		}
		return queued;
	}

	public void Submit(ReadOnlySpan<float> pcm)
	{
		ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(pcm);
		// Use the already established byte[] binding overload. One reusable
		// staging buffer; no per-block rental or managed allocation.
		bytes.CopyTo(_bytes);
		if (!SdlApi.PutAudioStreamData(_stream, _bytes, bytes.Length))
			throw Failure("queue PCM");
		int frames = bytes.Length / _bytesPerFrame;
		_knownQueued += frames;
		_protection.Submitted(_knownQueued);
		if (_profile) Interlocked.Add(ref _submitted, frames);
		if (_captureSession is { } session)
			_capture!.Publish(session, pcm);
	}

	public void ChangeSource(bool attached, bool preserveBufferedAudio)
	{
		ObserveQueuedFrames(); // attribute prior drain to the old frontier
		if (!preserveBufferedAudio)
			throw new InvalidOperationException("Submitted SDL PCM is committed; it cannot be cleared by a source switch.");
		_protection.ChangeAttachment(attached, _knownQueued);
		if (attached) _idleClock.ObserveAttachment();
	}

	// The render frontier has reached silence. No SDL call from composite
	// collapse, and no per-block graph inspection in the direct path.
	public void EndAttachment()
	{
		_protection.EndAfterNextSubmission();
	}

	// Preserve classification of already-queued idle zeros; an accepted
	// gesture resets the sleep deadline, not the native queue. The source
	// reports its actual reactivation before generating new active PCM.
	public void ObserveInputWake()
	{
		ObserveQueuedFrames();
		_idleClock.ObserveAttachment();
	}

	public AudioDevicePushObservation ObserveDiagnostics()
	{
		long min = Interlocked.Read(ref _minQueued);
		return new(Interlocked.Read(ref _submitted), Interlocked.Read(ref _consumed),
			min == long.MaxValue ? -1 : min, Interlocked.Read(ref _empty),
			_deviceRate, _deviceChannels, _devicePeriod, IsConsumptionRunning);
	}

	private static InvalidOperationException Failure(string operation)
		=> new($"SDL could not {operation}: {SdlApi.GetError()}");
}
