using System;

using Avalonia.Threading;

namespace Heresy.UserInterface.Documents;

/// <summary>One-shot UI-thread scheduling for editor history batches.</summary>
public static class DispatcherEditorHistoryScheduler
{
    public static IDisposable Schedule(TimeSpan delay, Action callback)
        => new ScheduledTick(delay, callback);

    private sealed class ScheduledTick : IDisposable
    {
        private readonly DispatcherTimer _timer;
        private Action? _callback;

        public ScheduledTick(TimeSpan delay, Action callback)
        {
            _callback = callback ?? throw new ArgumentNullException(nameof(callback));
            _timer = new DispatcherTimer { Interval = delay };
            _timer.Tick += OnTick;
            _timer.Start();
        }

        private void OnTick(object? sender, EventArgs args)
        {
            Action? callback = _callback;
            Dispose();
            callback?.Invoke();
        }

        public void Dispose()
        {
            _callback = null;
            _timer.Stop();
            _timer.Tick -= OnTick;
        }
    }
}
