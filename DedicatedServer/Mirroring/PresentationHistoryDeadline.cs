using System.Diagnostics;

namespace SimsOnline.DedicatedServer.Mirroring;

// Gathering and draining the ordered live cursor are separate asynchronous phases.
internal sealed class PresentationHistoryDeadline(long started)
{
    private long? _catchupStarted;

    internal bool Wait(bool completed, bool catchingUp, long now, TimeSpan limit)
    {
        if (!completed) return Stopwatch.GetElapsedTime(started, now) < limit;
        if (!catchingUp) return false;
        _catchupStarted ??= now;
        return Stopwatch.GetElapsedTime(_catchupStarted.Value, now) < limit;
    }
}
