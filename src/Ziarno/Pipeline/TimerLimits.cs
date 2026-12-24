namespace Ziarno.Pipeline;

/// <summary>The longest delay .NET timers accept; a longer one throws when the timer is created, which is after the paid work has started.</summary>
internal static class TimerLimits
{
    public const int MaxSeconds = 4_294_967;

    public static readonly TimeSpan Max = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
}
