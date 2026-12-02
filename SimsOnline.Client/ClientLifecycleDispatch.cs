using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.Client;

/// <summary>
/// Orders native lifecycle commands against the receive-time animation fast path.
/// One instance belongs to one connection. Completion means dispatch finished, not native success.
/// Source-linked into DedicatedServer.Tests.
/// </summary>
internal sealed class ClientLifecycleDispatch : IDisposable
{
    private readonly object _gate;
    private readonly Func<string, string> _trackBridgeAnimation;
    private readonly Dictionary<string, int> _pending = new(ReferenceEqualityComparer.Instance);
    private int _pendingCount;
    private bool _stopping;

    public ClientLifecycleDispatch(object gate, Func<string, string> trackBridgeAnimation)
    {
        _gate = gate;
        _trackBridgeAnimation = trackBridgeAnimation;
    }

    public int Pending { get { lock (_gate) return _pendingCount; } }
    public bool Stopping { get { lock (_gate) return _stopping; } }

    public bool Enqueue(string received, Func<string?> takeHeldPrefix,
        Func<string, bool, string> observe, Func<string, bool> write, Action<string> abandonBridge,
        bool routeAtReceipt = true)
    {
        lock (_gate)
        {
            if (_stopping) return false;
            if (IsLifecycle(received))
            {
                // Earlier held animation must precede this control, including a later despawn.
                string? prefix = takeHeldPrefix();
                if (prefix != null)
                {
                    bool prefixQueued = false;
                    try { prefixQueued = write(prefix); }
                    finally { if (!prefixQueued) abandonBridge(prefix); }
                    if (!prefixQueued) return false;
                }

                _pending.TryGetValue(received, out int count);
                _pending[received] = count + 1;
                _pendingCount++;
            }

            string dispatched = received;
            bool queued = false;
            try
            {
                // While controls wait, the observer must use the ordered bridge queue, not a ring hold.
                // Early join replies bypass receive-time routing but their animations still fence
                // newer ring events until the join drain has awaited their bridge dispatch.
                dispatched = !routeAtReceipt && received.Contains("\"sim_animation\"", StringComparison.Ordinal)
                    ? _trackBridgeAnimation(received) : observe(received, _pendingCount > 0);
                queued = write(dispatched);
                return queued;
            }
            finally
            {
                if (!queued)
                {
                    Complete(received);
                    abandonBridge(dispatched);
                }
            }
        }
    }

    public async Task<T> DispatchAsync<T>(string line, Func<Task<T>> dispatch)
    {
        try { return await dispatch(); }
        finally { Complete(line); }
    }

    private void Complete(string line)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(line, out int count)) return;
            if (count == 1) _pending.Remove(line);
            else _pending[line] = count - 1;
            _pendingCount--;
        }
    }

    private static bool IsLifecycle(string line)
    {
        // Normal animation and snapshot traffic needs no extra decode here.
        if (!line.Contains("\"sim_description_data\"", StringComparison.Ordinal)
            && !line.Contains("\"sim_spawned\"", StringComparison.Ordinal)
            && !line.Contains("\"sim_despawned\"", StringComparison.Ordinal)) return false;
        try
        {
            return PublicProtocolCodec.DecodeEvent(line) is
                ServerEvent.SimDescriptionData or ServerEvent.SimSpawned or ServerEvent.SimDespawned;
        }
        catch
        {
            // The ordinary dispatch path reports malformed frames.
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopping = true;
            _pending.Clear();
            _pendingCount = 0;
        }
    }
}
