using System;
using System.Threading;

namespace Heresy.Core.Sequencing;

/// <summary>
/// Shared root-render lifetime signal. RequestStop is safe from the host
/// thread; the PCM producer remains the sole owner of all cursor state.
/// An export token can also cancel without registering callbacks.
/// </summary>
public sealed class SequencingCancellation(CancellationToken external = default)
{
    private int _stopRequested;
    private CancellationToken _external = external;

    /// <summary>Before first committed realtime rendering, separate the
    /// input epoch from the installed render lifetime. Export and other
    /// callers retain the original external cancellation contract.</summary>
    public void DetachExternalCancellation() => _external = default;

    public bool IsCancellationRequested =>
        Volatile.Read(ref _stopRequested) != 0 || _external.IsCancellationRequested;

    public void RequestStop() => Interlocked.Exchange(ref _stopRequested, 1);

    public void ThrowIfCancellationRequested()
    {
        _external.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _stopRequested) != 0)
            throw new OperationCanceledException("Sequencing was stopped.");
    }
}
