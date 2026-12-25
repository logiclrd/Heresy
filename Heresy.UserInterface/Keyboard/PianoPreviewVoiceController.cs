using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.Render.Samples;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Keyboard;

public enum PianoVoiceActionKind { Start, Release, Cut }

public sealed record PianoPreviewVoice(
    uint VoiceId, uint PressId, int ChromaticNote,
    double PitchMultiplier, bool Released = false)
{
    public int? MidiChannel { get; init; }
    public double Level { get; init; } = 1;
    public double BendFactor { get; init; } = 1;
    public bool IsMidi => MidiChannel.HasValue;
}

public sealed record PianoVoiceAction(
    PianoVoiceActionKind Kind, PianoPreviewVoice Voice);

/// <summary>
/// Pure renderer-independent voice-lifetime state machine. It does not
/// inspect key state, Caps Lock, or modifier flags; all policy arrives in
/// PianoPreviewEvents. Different sources may share this controller.
/// </summary>
public sealed class PianoPreviewVoiceController
{
    // Release tails are tracked for F8 and neighbour cuts; an ISound does
    // not report asynchronous natural EOF to this UI class. Bound history.
    public const int MaximumTrackedVoices = 512;

    private readonly List<PianoPreviewVoice> _voices = [];
    private readonly Dictionary<(bool Midi, uint Press), uint> _voiceForPress = [];
    private readonly Func<uint>? _allocateVoiceId;
    private uint _nextVoiceId;

    public PianoPreviewVoiceController(uint voiceIdBase, Func<uint>? allocateVoiceId = null)
    {
        _nextVoiceId = voiceIdBase;
        _allocateVoiceId = allocateVoiceId;
    }

    public IReadOnlyList<PianoPreviewVoice> Voices => _voices.ToArray();
    public IReadOnlyList<PianoPreviewVoice> SoundingNotes =>
        _voices.Where(v => !v.Released).ToArray();

    public IReadOnlyList<PianoVoiceAction> Apply(PianoPreviewEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        List<PianoVoiceAction> actions = [];

        switch (evt)
        {
            case PianoPreviewNoteOn start:
                if (_voiceForPress.ContainsKey((start.MidiChannel.HasValue, start.PressId)))
                    return actions;

                if (start.SuppressNeighbours && !start.MidiChannel.HasValue)
                    foreach (PianoPreviewVoice previous in _voices.ToArray())
                        if (!previous.IsMidi && Math.Abs(previous.ChromaticNote - start.ChromaticNote) < 3)
                            Cut(previous, actions);

                // Also cap release-tail history, which may have naturally
                // finished long ago. Never let editor-side tracking grow
                // without bound during repeated one-shot previews.
                // Each domain has its own cap: MIDI saturation cannot evict PC notes.
                var domain = _voices.Where(v => v.IsMidi == start.MidiChannel.HasValue).ToArray();
                if (domain.Length >= MaximumTrackedVoices)
                    Cut(domain.FirstOrDefault(v => v.Released) ?? domain[0], actions);

                if (_nextVoiceId == uint.MaxValue)
                    throw new InvalidOperationException("Preview voice IDs exhausted.");
                PianoPreviewVoice voice = new(
                    _allocateVoiceId?.Invoke() ?? _nextVoiceId++, start.PressId,
                    start.ChromaticNote, start.PitchMultiplier)
                {
                    MidiChannel = start.MidiChannel,
                    Level = start.Level,
                    BendFactor = start.BendFactor
                };
                _voices.Add(voice);
                _voiceForPress.Add((voice.IsMidi, start.PressId), voice.VoiceId);
                actions.Add(new(PianoVoiceActionKind.Start, voice));
                break;

            case PianoPreviewNoteOff off:
                if (_voiceForPress.Remove((off.IsMidi, off.PressId), out uint voiceId))
                {
                    int index = _voices.FindIndex(v => v.VoiceId == voiceId);
                    if (index >= 0)
                    {
                        PianoPreviewVoice current = _voices[index];
                        if (!current.Released)
                        {
                            _voices[index] = current with { Released = true };
                            actions.Add(new(PianoVoiceActionKind.Release, current));
                        }
                    }
                }
                break;

            case PianoPreviewStopAll:
                foreach (PianoPreviewVoice previous in _voices)
                    actions.Add(new(PianoVoiceActionKind.Cut, previous));
                _voices.Clear();
                _voiceForPress.Clear();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(evt));
        }
        return actions;
    }

    public IReadOnlyList<PianoVoiceAction> CutMidi()
    {
        List<PianoVoiceAction> actions = [];
        foreach (var voice in _voices.ToArray())
            if (voice.IsMidi) Cut(voice, actions);
        return actions;
    }

    public IReadOnlyList<PianoPreviewVoice> SetMidiBend(int channel, double factor)
    {
        List<PianoPreviewVoice> changed = [];
        for (int i = 0; i < _voices.Count; i++)
        {
            if (_voices[i].MidiChannel != channel) continue;
            var voice = _voices[i] with { BendFactor = factor };
            _voices[i] = voice;
            changed.Add(voice);
        }
        return changed;
    }

    public void Discard(PianoPreviewVoice voice)
    {
        _voices.RemoveAll(v => v.VoiceId == voice.VoiceId);
        if (_voiceForPress.TryGetValue((voice.IsMidi, voice.PressId), out uint found)
            && found == voice.VoiceId)
            _voiceForPress.Remove((voice.IsMidi, voice.PressId));
    }

    private void Cut(PianoPreviewVoice voice, List<PianoVoiceAction> actions)
    {
        _voices.Remove(voice);
        if (_voiceForPress.TryGetValue((voice.IsMidi, voice.PressId), out uint id)
            && id == voice.VoiceId)
            _voiceForPress.Remove((voice.IsMidi, voice.PressId));
        actions.Add(new(PianoVoiceActionKind.Cut, voice));
    }
}

/// <summary>
/// Transport adapter shared by Sample and Synth. Key events are serialized
/// into ordered live-note commands; the views provide only their Source ID,
/// transport, and optional legacy F8 global-stop callback.
/// </summary>
public interface IMidiPreviewTarget
{
    event Action? OwnershipInvalidated;
    Task HandleAsync(PianoPreviewEvent evt);
    Task SetMidiBendAsync(int channel, double factor, long? timestamp);
    Task StopMidiAsync();
    void Invalidate();
    void InputConnectionChanged(bool connected) { }
}

public sealed class PianoPreviewPlaybackController : IMidiPreviewTarget
{
    public const uint SynthVoiceIdBase = 0x464D0000;
    public const uint SampleVoiceIdBase = 0x53410000;

    // One process-wide identity space for editor-owned voices, rather than
    // restarting the old per-editor counter when a dialog or graph opens.
    private static long _nextEditorVoiceId = 0x60000000;
    internal static uint AllocateVoiceId() => checked((uint)Interlocked.Increment(ref _nextEditorVoiceId));

    private readonly PianoPreviewVoiceController _voices;
    private readonly ObjectId _sourceId;
    private readonly PatternLiveAuditionActions? _audition;
    private readonly Func<Task>? _globalStop;
    private readonly Action<string>? _onError;
    private readonly Func<SampleSound?>? _prepareSamplePreview;
    // Entries exist only for actual starts; null token denotes ordinary PC
    // playback. A tracked note with no entry is a silent placeholder.
    private readonly Dictionary<uint, PreviewPitchControl?> _started = [];
    private Task _queue = Task.CompletedTask;
    private long _allEpoch, _midiEpoch;
    private CancellationTokenSource _allCancellation = new(), _midiCancellation = new();
    private int _pendingMidi;
    private bool _closed, _overloaded;

    public PianoPreviewPlaybackController(
        ObjectId sourceId, uint voiceIdBase,
        PatternLiveAuditionActions? audition,
        Func<Task>? globalStop = null, Action<string>? onError = null,
        Func<SampleSound?>? prepareSamplePreview = null)
    {
        _sourceId = sourceId;
        _voices = new PianoPreviewVoiceController(voiceIdBase, AllocateVoiceId);
        _audition = audition;
        _globalStop = globalStop;
        _onError = onError;
        _prepareSamplePreview = prepareSamplePreview;
    }

    public event Action? OwnershipInvalidated;

    public bool HasVoices => _voices.Voices.Count != 0 || _pendingMidi != 0;
    public IReadOnlyList<PianoPreviewVoice> SoundingNotes => _voices.SoundingNotes;

    public Task HandleAsync(PianoPreviewEvent evt)
    {
        if (_closed) return Task.CompletedTask;
        if (evt is PianoPreviewStopAll)
        {
            OwnershipInvalidated?.Invoke();
            CancelAll();
            Task? globalStop = _globalStop?.Invoke();
            return Append(async () =>
            {
                var actions = _voices.Apply(evt);
                if (globalStop is not null)
                {
                    _started.Clear();
                    await globalStop;
                }
                else await SendActionsAsync(actions, null);
            });
        }

        bool midi = evt is PianoPreviewNoteOn { MidiChannel: not null }
            or PianoPreviewNoteOff { IsMidi: true };
        return Admit(async () => await SendActionsAsync(_voices.Apply(evt), evt.InputTimestamp), midi);
    }

    public Task SetMidiBendAsync(int channel, double factor, long? timestamp)
        => Admit(async () =>
        {
            foreach (var voice in _voices.SetMidiBend(channel, factor))
                if (_activeAllEpoch == _allEpoch && _activeMidiEpoch == _midiEpoch
                    && _started.TryGetValue(voice.VoiceId, out var control) && control is not null)
                    await SendAsync(voice, [new SetExternalPreviewPitchCommand(control, factor)], timestamp, Admission(voice));
        }, midi: true);

    public Task StopMidiAsync()
    {
        CancelMidi();
        return Append(() => SendActionsAsync(_voices.CutMidi(), null));
    }

    // Global transport replacement has already cut PCM; fence queued
    // starts and forget ownership without issuing commands into that session.
    public void Invalidate()
    {
        OwnershipInvalidated?.Invoke();
        CancelAll();
        _ = Append(() =>
        {
            _voices.Apply(new PianoPreviewStopAll());
            _started.Clear();
            return Task.CompletedTask;
        });
    }

    /// <summary>Explicit restart for incompatible Sample encoding replacement.
    /// Placeholder notes remain silent until a source is published.</summary>
    public Task RestartSoundingAsync()
        => Admit(async () =>
        {
            foreach (var voice in _voices.SoundingNotes)
            {
                if (_activeAllEpoch != _allEpoch || (voice.IsMidi && _activeMidiEpoch != _midiEpoch)) continue;
                if (!_started.ContainsKey(voice.VoiceId)) continue;
                if (!voice.IsMidi)
                {
                    await SendAsync(voice, [new NoteCutCommand(),
                        new StartNoteCommand(_sourceId, PitchMultiplier: voice.PitchMultiplier)], null, Admission(voice));
                }
                else
                {
                    await SendAsync(voice, [new NoteCutCommand()], null);
                    _started.Remove(voice.VoiceId);
                    await StartAsync(voice, null);
                }
            }
        });

    public Task UpdateSampleSoundingAsync(SampleSound prepared)
        => Admit(async () =>
        {
            foreach (var voice in _voices.SoundingNotes)
                if (_activeAllEpoch == _allEpoch && (!voice.IsMidi || _activeMidiEpoch == _midiEpoch) && _started.ContainsKey(voice.VoiceId))
                    await SendAsync(voice, [new UpdateSamplePreviewCommand(prepared)], null, Admission(voice));
        });

    /// <summary>Publish one current qualified sound, replacing existing PCM
    /// without restart and starting the still-live placeholders at frame zero.
    /// The source assignment shares the same ordered queue as both input domains.</summary>
    public async Task<bool> ReplaceSampleSoundingPcmAsync(SampleSound prepared,
        Func<bool> isCurrent, Action? publish = null)
    {
        bool completed = false;
        long epoch = _allEpoch, midiEpoch = _midiEpoch;
        await Append(async () =>
        {
            if (!isCurrent() || _closed) return;
            _activeAllEpoch = epoch;
            _activeMidiEpoch = midiEpoch;
            // A panic may have been admitted while this publication was
            // queued. Publish the ready source, but do not resurrect its voices.
            publish?.Invoke();
            if (epoch != _allEpoch)
            {
                completed = true;
                return;
            }
            var held = _voices.SoundingNotes
                .Where(v => !v.IsMidi || midiEpoch == _midiEpoch).ToArray();
            uint[] voiceIds = held.Where(v => _started.ContainsKey(v.VoiceId))
                .Select(v => v.VoiceId).ToArray();
            if (_audition is not null && voiceIds.Length != 0)
                await _audition.SendEventAsync(new LivePlaybackEvent(
                    ChannelTarget.AllVirtual, [new ReplaceSamplePreviewPcmCommand(prepared, voiceIds)]) { AdmissionCancellation = _allCancellation.Token });
            // An intervening panic/closure must not promote another placeholder.
            if (!isCurrent() || _activeAllEpoch != _allEpoch) return;
            foreach (var voice in held)
            {
                if (_activeAllEpoch != _allEpoch || !isCurrent()) return;
                if (!_started.ContainsKey(voice.VoiceId))
                    await StartAsync(voice, null, prepared);
            }
            completed = true;
        });
        return completed;
    }

    public Task StopOwnVoicesAsync()
    {
        OwnershipInvalidated?.Invoke();
        CancelAll();
        return Append(() => SendActionsAsync(_voices.Apply(new PianoPreviewStopAll()), null));
    }

    public Task CloseAsync()
    {
        _closed = true;
        return StopOwnVoicesAsync();
    }

    private long _activeAllEpoch, _activeMidiEpoch;

    private void CancelMidi()
    {
        _midiEpoch++;
        _midiCancellation.Cancel();
        _midiCancellation.Dispose();
        _midiCancellation = new();
    }

    private void CancelAll()
    {
        _allEpoch++;
        _allCancellation.Cancel();
        _allCancellation.Dispose();
        _allCancellation = new();
        CancelMidi();
    }

    private CancellationToken Admission(PianoPreviewVoice voice)
        => voice.IsMidi ? _midiCancellation.Token : _allCancellation.Token;

    private Task Admit(Func<Task> operation, bool midi = false)
    {
        if (_closed) return Task.CompletedTask;
        if (midi && _pendingMidi >= 4096)
        {
            if (_overloaded) return Task.CompletedTask;
            _overloaded = true;
            _onError?.Invoke("MIDI preview backlog exceeded; MIDI notes stopped.");
            return StopMidiAsync();
        }
        long epoch = _allEpoch, midiEpoch = _midiEpoch;
        if (midi) _pendingMidi++;
        return Append(async () =>
        {
            try
            {
                if (_closed || epoch != _allEpoch || (midi && midiEpoch != _midiEpoch)) return;
                _activeAllEpoch = epoch;
                _activeMidiEpoch = midiEpoch;
                await operation();
            }
            finally { if (midi && --_pendingMidi == 0) _overloaded = false; }
        });
    }

    private Task Append(Func<Task> operation)
    {
        Task predecessor = _queue;
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue = completion.Task;
        _ = RunAfterAsync(predecessor, operation, completion);
        return completion.Task;
    }

    private async Task RunAfterAsync(Task predecessor, Func<Task> operation, TaskCompletionSource completion)
    {
        try
        {
            await predecessor;
            await operation();
        }
        catch (Exception ex) { _onError?.Invoke($"Preview playback failed: {ex.Message}"); }
        finally { completion.TrySetResult(); }
    }

    private async Task SendActionsAsync(IReadOnlyList<PianoVoiceAction> actions, long? timestamp)
    {
        foreach (var action in actions)
        {
            var voice = action.Voice;
            if (action.Kind == PianoVoiceActionKind.Start)
            {
                if (_closed || _activeAllEpoch != _allEpoch || (voice.IsMidi && _activeMidiEpoch != _midiEpoch))
                {
                    _voices.Discard(voice);
                    continue;
                }
                await StartAsync(voice, timestamp);
            }
            else if (_started.ContainsKey(voice.VoiceId))
            {
                if (action.Kind == PianoVoiceActionKind.Cut) _started.Remove(voice.VoiceId);
                await SendAsync(voice, [action.Kind == PianoVoiceActionKind.Cut
                    ? new NoteCutCommand() : new NoteOffCommand()], timestamp);
            }
            else if (action.Kind == PianoVoiceActionKind.Release)
                _voices.Discard(voice); // no release tail for a silent placeholder
        }
    }

    private async Task StartAsync(PianoPreviewVoice voice, long? timestamp, SampleSound? supplied = null)
    {
        if (_closed || _activeAllEpoch != _allEpoch || (voice.IsMidi && _activeMidiEpoch != _midiEpoch)) return;
        if (_audition is null)
        {
            _voices.Discard(voice);
            _onError?.Invoke("Realtime audition is unavailable in this host.");
            return;
        }
        try
        {
            SampleSound? sample = supplied ?? _prepareSamplePreview?.Invoke();
            if (_prepareSamplePreview is not null && sample is null) return;
            PreviewPitchControl? token = voice.IsMidi ? new() : null;
            SetExternalPreviewPitchCommand? pitch = token is null ? null : new(token, voice.BendFactor);
            NoteCommand command = sample is not null
                ? new StartSamplePreviewCommand(sample, voice.PitchMultiplier)
                    { InitialPitch = pitch, InitialVolume = voice.Level }
                : pitch is not null
                    ? new StartDirectPreviewCommand(_sourceId, voice.PitchMultiplier, pitch, initialVolume: voice.Level)
                    : new StartNoteCommand(_sourceId, PitchMultiplier: voice.PitchMultiplier);
            _started.Add(voice.VoiceId, token);
            await SendAsync(voice, [command], timestamp, Admission(voice));
        }
        catch
        {
            _started.Remove(voice.VoiceId);
            _voices.Discard(voice);
            throw;
        }
    }

    private Task SendAsync(PianoPreviewVoice voice, IReadOnlyList<NoteCommand> commands, long? timestamp, CancellationToken admission = default)
        => _audition?.SendEventAsync(new LivePlaybackEvent(ChannelTarget.Virtual(voice.VoiceId), commands)
            { InputTimestamp = timestamp, AdmissionCancellation = admission }) ?? Task.CompletedTask;
}
