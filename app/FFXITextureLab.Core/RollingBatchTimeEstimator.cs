namespace FFXITextureLab.Core;

/// <summary>
/// Estimates a large batch from a recent completion window instead of projecting startup and
/// cold-cache costs across the entire queue. Callers deliberately choose a warm-up size suited to
/// their workload; until that sample exists, no numeric estimate is returned.
/// </summary>
public sealed class RollingBatchTimeEstimator
{
    private readonly int _windowCompleted;
    private readonly TimeSpan _minimumElapsed;
    private readonly Queue<Sample> _samples = [];

    public RollingBatchTimeEstimator(
        int minimumCompleted,
        int windowCompleted,
        TimeSpan minimumElapsed)
    {
        if (minimumCompleted <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumCompleted));
        }
        if (windowCompleted <= 0 || windowCompleted > minimumCompleted)
        {
            throw new ArgumentOutOfRangeException(nameof(windowCompleted));
        }
        if (minimumElapsed < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumElapsed));
        }
        MinimumCompleted = minimumCompleted;
        _windowCompleted = windowCompleted;
        _minimumElapsed = minimumElapsed;
    }

    public int MinimumCompleted { get; }

    public TimeSpan? Estimate(TimeSpan elapsed, int completed, int remaining)
    {
        if (elapsed < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        }
        completed = Math.Max(0, completed);
        remaining = Math.Max(0, remaining);
        if (_samples.Count > 0 && completed < _samples.Last().Completed)
        {
            _samples.Clear();
        }
        if (_samples.Count == 0 || completed > _samples.Last().Completed)
        {
            _samples.Enqueue(new Sample(elapsed, completed));
        }
        if (remaining == 0)
        {
            return TimeSpan.Zero;
        }
        if (completed < MinimumCompleted || elapsed < _minimumElapsed)
        {
            return null;
        }

        var windowStart = Math.Max(0, completed - _windowCompleted);
        while (_samples.Count > 1 && _samples.ElementAt(1).Completed <= windowStart)
        {
            _samples.Dequeue();
        }
        var first = _samples.Peek();
        var last = _samples.Last();
        var completedDelta = last.Completed - first.Completed;
        var secondsDelta = (last.Elapsed - first.Elapsed).TotalSeconds;
        if (completedDelta <= 0 || secondsDelta <= 0)
        {
            return null;
        }
        var seconds = remaining * secondsDelta / completedDelta;
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > TimeSpan.MaxValue.TotalSeconds)
        {
            return null;
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private sealed record Sample(TimeSpan Elapsed, int Completed);
}
