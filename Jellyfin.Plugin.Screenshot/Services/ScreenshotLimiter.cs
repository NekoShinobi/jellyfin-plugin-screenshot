using Jellyfin.Plugin.Screenshot.Configuration;

namespace Jellyfin.Plugin.Screenshot.Services;

/// <summary>
/// Bounds how many screenshot FFmpeg runs happen at once, across the server and per user.
/// Requests over the limit wait for a slot up to the configured time.
/// </summary>
public sealed class ScreenshotLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _perUser = new();
    private int _running;
    private TaskCompletionSource _released = NewSignal();

    internal Func<CaptureLimits> Limits { get; init; } = () => CaptureLimits.Current;

    internal int Running
    {
        get { lock (_gate) return _running; }
    }

    /// <summary>
    /// Waits for a free slot. Returns a lease to dispose when FFmpeg has finished, or null when
    /// no slot became free within the configured wait. Throws if <paramref name="token"/> is cancelled.
    /// </summary>
    internal async Task<IDisposable?> TryAcquireAsync(Guid userId, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(Limits().ScreenshotWait);
        while (true)
        {
            Task released;
            lock (_gate)
            {
                // Read the settings on every attempt so saved changes apply to waiting requests.
                var limits = Limits();
                _perUser.TryGetValue(userId, out var mine);
                if (_running < limits.Screenshots && mine < limits.ScreenshotsPerUser)
                {
                    _running++;
                    _perUser[userId] = mine + 1;
                    return new Lease(this, userId);
                }
                released = _released.Task;
            }
            try
            {
                await released.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    private void Release(Guid userId)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            _running--;
            if (--_perUser[userId] == 0) _perUser.Remove(userId);
            signal = _released;
            _released = NewSignal();
        }
        signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Lease(ScreenshotLimiter owner, Guid userId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(userId);
        }
    }
}
