namespace RelayLink.Server.Runtime;

// Only the head of the queue may replenish and spend the shared tokens.
internal sealed class TokenBucketRateLimiter
{
    private readonly LinkedList<TaskCompletionSource> queue = [];
    private readonly int bytesPerSecond;
    private readonly int burstBytes;
    private readonly TimeProvider clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private double available;
    private long updatedAt;

    internal TokenBucketRateLimiter(int bytesPerSecond, int burstBytes, TimeProvider? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.bytesPerSecond = bytesPerSecond;
        this.burstBytes = burstBytes;
        this.clock = clock ?? TimeProvider.System;
        this.delay = delay ?? ((duration, token) => Task.Delay(duration, this.clock, token));
        available = burstBytes;
        updatedAt = this.clock.GetTimestamp();
    }

    internal async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedListNode<TaskCompletionSource> node;
        lock (queue)
        {
            node = queue.AddLast(turn);
            if (queue.First == node) turn.SetResult();
        }

        try
        {
            await turn.Task.WaitAsync(cancellationToken);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = clock.GetTimestamp();
                available = Math.Min(burstBytes, available + clock.GetElapsedTime(updatedAt, now).TotalSeconds * bytesPerSecond);
                updatedAt = now;
                if (available >= bytes)
                {
                    available -= bytes;
                    return;
                }
                var wait = TimeSpan.FromSeconds((bytes - available) / bytesPerSecond);
                await delay(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, cancellationToken);
            }
        }
        finally
        {
            lock (queue)
            {
                var wasHead = queue.First == node;
                queue.Remove(node);
                if (wasHead) queue.First?.Value.SetResult();
            }
        }
    }
}
