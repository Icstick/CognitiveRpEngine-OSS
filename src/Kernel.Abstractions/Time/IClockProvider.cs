namespace CognitiveRp.Kernel.Abstractions.Time;

public enum EngineMode { Companion, NarrativeRp }
public enum CommitState { Committed, EphemeralSwipe }
public enum ChannelScope { Private, SocialGroup, SceneEnsemble }
public enum DpoRejectionSource { UserSwipe, Stage1Linter, ExplicitUserVoiceTag }

/// <summary>H1 Hook: All Kernel/Driver/Sandbox wall-clock reads must use this abstraction.</summary>
public interface IClockProvider
{
    double CurrentWallUnixSeconds { get; }
    TimeZoneInfo LocalTimeZone { get; }
}
