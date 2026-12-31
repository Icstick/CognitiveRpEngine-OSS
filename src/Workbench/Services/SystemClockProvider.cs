using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Workbench.Services;

public sealed class SystemClockProvider : IClockProvider
{
    public double CurrentWallUnixSeconds => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
}
