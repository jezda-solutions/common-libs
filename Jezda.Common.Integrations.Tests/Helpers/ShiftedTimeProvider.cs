namespace Jezda.Common.Integrations.Tests.Helpers;

/// <summary>
/// The system clock moved forward by <see cref="Shift"/>, so a test can pass a circuit breaker's
/// break duration without waiting. Timers and timestamps stay real.
/// </summary>
public sealed class ShiftedTimeProvider : TimeProvider
{
    public TimeSpan Shift { get; set; }

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Shift;

    /// <summary>
    /// Called with the due time of every timer created through this provider, before it starts. Polly
    /// waits out a retry delay on such a timer, so a test can tell the moment a delay begins — which
    /// is after the inner strategies, the circuit breaker included, have recorded the attempt.
    /// </summary>
    public Action<TimeSpan>? TimerCreated { get; set; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        TimerCreated?.Invoke(dueTime);
        return base.CreateTimer(callback, state, dueTime, period);
    }
}
