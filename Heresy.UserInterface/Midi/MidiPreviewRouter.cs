using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Views;

namespace Heresy.UserInterface.Midi;

/// <summary>Optional semantic control, delivered synchronously in input order.
/// Unlike a preview gesture, Program Change has no press ownership.</summary>
internal interface IMidiProgramChangeTarget
{
    void SelectMidiProgram(int program);
}

/// <summary>Single dispatcher-owned consumer. A device generation owns raw
/// channel bend; the effective application editor owns articulations. Neither
/// native window activation nor the PC keyboard's focus changes that context.</summary>
internal sealed class MidiPreviewRouter : IDisposable
{
    private readonly MidiDeviceService? _service;
    private readonly int[] _bend = Enumerable.Repeat(8192, 16).ToArray();
    private readonly Dictionary<(int Channel, int Note), uint> _held = [];
    private readonly List<(object Id, IMidiPreviewTarget? Target)> _modals = [];
    private IMidiPreviewTarget? _baseTarget, _target;
    private ulong? _generation;
    private uint _nextPress;
    private double _sensitivity = 2;
    private bool _velocity = true;
    private bool _disposed;

    internal MidiPreviewRouter(MidiDeviceService? service = null)
    {
        _service = service;
        if (service is null) return;
        service.InputConnected += Connect;
        service.MessageReceived += Receive;
        service.InputTerminated += Terminate;
        service.StateChanged += NotifyPreferences;
    }

    internal event Action? PreferencesChanged;
    internal bool InputConnected => _service?.State.Input.IsConnected ?? _generation.HasValue;
    internal bool UseVelocity
    {
        get => _velocity;
        set { if (_velocity == value) return; _velocity = value; NotifyPreferences(); }
    }
    internal double Sensitivity
    {
        get => _sensitivity;
        set
        {
            if (!(value >= 0 && value <= 96)) throw new ArgumentOutOfRangeException(nameof(value));
            if (_sensitivity == value) return;
            _sensitivity = value;
            for (int channel = 0; channel < 16; channel++)
                _ = _target?.SetMidiBendAsync(channel, BendFactor(_bend[channel], value), null);
        }
    }

    internal static double NotePitch(int note) => Math.Pow(2, (note - 60) / 12.0);
    internal static double BendFactor(int raw, double sensitivity)
        => Math.Pow(2, sensitivity * (raw - 8192) / (8192.0 * 12));

    private void NotifyPreferences()
    {
        _baseTarget?.InputConnectionChanged(InputConnected);
        if (!ReferenceEquals(_target, _baseTarget)) _target?.InputConnectionChanged(InputConnected);
        PreferencesChanged?.Invoke();
    }

    internal void Connect(MidiDeviceSelection selection)
    {
        if (_disposed || selection.Generation is not { } generation) return;
        CutMidi();
        _generation = generation;
        Array.Fill(_bend, 8192);
        NotifyPreferences();
    }

    internal void Terminate(MidiInputTermination termination)
    {
        if (_disposed || termination.Generation != _generation) return;
        CutMidi();
        _generation = null;
        Array.Fill(_bend, 8192);
        NotifyPreferences();
    }

    internal void Receive(MidiDeviceEvent evt)
    {
        if (_disposed || evt.Generation != _generation) return;
        if (evt.Kind == MidiEventKind.PitchBend)
        {
            _bend[evt.Channel] = evt.Value;
            _ = _target?.SetMidiBendAsync(evt.Channel, BendFactor(evt.Value, _sensitivity), evt.Timestamp);
            return;
        }
        if (evt.Kind == MidiEventKind.ProgramChange)
        {
            if (_target is IMidiProgramChangeTarget programTarget)
                programTarget.SelectMidiProgram(evt.Value);
            return;
        }
        if (_target is not { } target) return;
        var key = (evt.Channel, evt.Value);
        if (_held.Remove(key, out uint old))
            _ = target.HandleAsync(new PianoPreviewNoteOff(old) { IsMidi = true, InputTimestamp = evt.Timestamp });
        if (evt.Kind != MidiEventKind.NoteOn || evt.Velocity == 0) return;
        uint press = checked(++_nextPress);
        _held.Add(key, press);
        _ = target.HandleAsync(new PianoPreviewNoteOn(press, evt.Value - 60, NotePitch(evt.Value), false)
        {
            MidiChannel = evt.Channel,
            MidiVelocity = evt.Velocity,
            ExactOnsetPitch = Math.Pow(2.0, (evt.Value - 60 + _sensitivity * (_bend[evt.Channel] - 8192) / 8192.0) / 12.0),
            Level = _velocity ? evt.Velocity / 127.0 : 1.0,
            BendFactor = BendFactor(_bend[evt.Channel], _sensitivity),
            InputTimestamp = evt.Timestamp
        });
    }

    internal void SetBaseTarget(IMidiPreviewTarget? target)
    {
        _baseTarget = target;
        target?.InputConnectionChanged(InputConnected);
        RefreshTarget();
    }

    internal IDisposable PushModal(IMidiPreviewTarget? target)
    {
        object id = new();
        _modals.Add((id, target));
        RefreshTarget();
        return new ModalScope(this, id);
    }

    private void PopModal(object id)
    {
        _modals.RemoveAll(entry => ReferenceEquals(entry.Id, id));
        RefreshTarget();
    }

    private sealed class ModalScope(MidiPreviewRouter router, object id) : IDisposable
    {
        public void Dispose() => router.PopModal(id);
    }

    private void RefreshTarget()
    {
        var next = _disposed ? null : _modals.Count == 0 ? _baseTarget : _modals[^1].Target;
        if (ReferenceEquals(next, _target)) return;
        CutMidi();
        if (_target is not null) _target.OwnershipInvalidated -= ClearHeld;
        _target = next;
        if (_target is not null) _target.OwnershipInvalidated += ClearHeld;
    }

    private void ClearHeld() => _held.Clear();

    private void CutMidi()
    {
        ClearHeld();
        _ = _target?.StopMidiAsync();
    }

    internal void InvalidateTransport()
    {
        ClearHeld();
        _target?.Invalidate();
        if (!ReferenceEquals(_baseTarget, _target)) _baseTarget?.Invalidate();
        foreach (var modal in _modals)
            if (!ReferenceEquals(modal.Target, _target)) modal.Target?.Invalidate();
    }

    internal Task PanicAsync() => _target?.HandleAsync(new PianoPreviewStopAll()) ?? Task.CompletedTask;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RefreshTarget();
        if (_service is not null)
        {
            _service.InputConnected -= Connect;
            _service.MessageReceived -= Receive;
            _service.InputTerminated -= Terminate;
            _service.StateChanged -= NotifyPreferences;
        }
    }
}

/// <summary>Application-relative modal boundaries. Managed dialogs declare
/// their lifetime at ShowDialog, not activation; native pickers use the same
/// suspension scope. Modeless Synth children inherit their owner's router.</summary>
internal static class MidiPreviewWindowContext
{
    private static readonly ConditionalWeakTable<Window, MidiPreviewRouter> Routers = new();

    internal static void Register(Window window, MidiPreviewRouter router)
    {
        Routers.Add(window, router);
        window.Closed += (_, _) => Routers.Remove(window);
    }

    internal static void RegisterSynthChild(Window child, Window owner)
    {
        if (!Routers.TryGetValue(owner, out var router)) return;
        Register(child, router);
        child.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.F8 || e.Handled) return;
            e.Handled = true;
            _ = router.PanicAsync();
        }, RoutingStrategies.Tunnel);
    }

    internal static IDisposable? Suspend(Window owner)
        => Routers.TryGetValue(owner, out var router) ? router.PushModal(null) : null;

    private static IDisposable? Enter(Window dialog, Window owner)
    {
        if (!Routers.TryGetValue(owner, out var router)) return null;
        Register(dialog, router);
        var target = dialog switch
        {
            SampleEditorDialog sample => sample.PreviewPlayback,
            SampleConversionDialog conversion => conversion.PreviewPlayback,
            _ => null
        };
        if (dialog is SampleEditorDialog sampleDialog) sampleDialog.PianoTest.BindMidi(router);
        if (dialog is SampleConversionDialog convertDialog) convertDialog.PianoTest.BindMidi(router);
        return router.PushModal(target);
    }

    internal static async Task<TResult> ShowAuditionDialog<TResult>(this Window dialog, Window owner)
    {
        using var context = Enter(dialog, owner);
        try { return await dialog.ShowDialog<TResult>(owner); }
        finally { Routers.Remove(dialog); }
    }

    internal static async Task ShowAuditionDialog(this Window dialog, Window owner)
    {
        using var context = Enter(dialog, owner);
        try { await dialog.ShowDialog(owner); }
        finally { Routers.Remove(dialog); }
    }
}
