using System.Collections.Concurrent;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Tracks failed password verification attempts per client and share code to prevent brute-force guessing.
/// </summary>
public interface IPasswordRateLimiter
{
    /// <summary>
    /// Checks whether the key is currently rate-limited and returns the remaining lockout seconds if so.
    /// </summary>
    bool TryGetRetryAfterSeconds(string key, DateTime utcNow, out int retryAfterSeconds);

    /// <summary>
    /// Records a failed password attempt for the key.
    /// </summary>
    void RecordFailure(string key, DateTime utcNow);

    /// <summary>
    /// Clears failure history for the key after a successful verification.
    /// </summary>
    void Reset(string key);
}

/// <summary>
/// In-memory sliding-window password brute-force limiter.
/// </summary>
public sealed class SlidingWindowPasswordRateLimiter : IPasswordRateLimiter
{
    private readonly int _maxAttempts;
    private readonly TimeSpan _window;
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _attempts = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="SlidingWindowPasswordRateLimiter"/> class.
    /// </summary>
    public SlidingWindowPasswordRateLimiter(int maxAttempts = 5, TimeSpan? window = null)
    {
        _maxAttempts = Math.Max(1, maxAttempts);
        _window = window ?? TimeSpan.FromMinutes(5);
    }

    /// <inheritdoc />
    public bool TryGetRetryAfterSeconds(string key, DateTime utcNow, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!_attempts.TryGetValue(key, out var queue))
        {
            return false;
        }

        lock (queue)
        {
            Prune(queue, utcNow);
            if (queue.Count < _maxAttempts)
            {
                return false;
            }

            var oldest = queue.Peek();
            var remaining = (oldest + _window) - utcNow;
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            return true;
        }
    }

    /// <inheritdoc />
    public void RecordFailure(string key, DateTime utcNow)
    {
        var queue = _attempts.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (queue)
        {
            Prune(queue, utcNow);
            queue.Enqueue(utcNow);
        }
    }

    /// <inheritdoc />
    public void Reset(string key)
    {
        _attempts.TryRemove(key, out _);
    }

    private void Prune(Queue<DateTime> queue, DateTime utcNow)
    {
        var cutoff = utcNow - _window;
        while (queue.Count > 0 && queue.Peek() <= cutoff)
        {
            queue.Dequeue();
        }
    }
}
