namespace CognitiveRp.Drivers.Theatre;

public sealed record SceneClockState(
    double SceneTs,
    int SceneTurn,
    string SceneLabel,
    int ChapterIndex = 1)
{
    public SceneClockState AdvanceOnSceneAction(double? explicitSceneTs, double defaultStepSeconds = 60.0)
    {
        double nextSceneTs = explicitSceneTs.HasValue && explicitSceneTs.Value >= SceneTs
            ? explicitSceneTs.Value
            : SceneTs + Math.Max(0.0, defaultStepSeconds);

        return this with
        {
            SceneTs = nextSceneTs,
            SceneTurn = SceneTurn + 1
        };
    }

    public SceneClockState AdvanceByTimeSkip(double advanceSceneSeconds, string? targetSceneLabel = null, bool advanceChapter = false)
    {
        if (advanceSceneSeconds < 0.0 || double.IsNaN(advanceSceneSeconds) || double.IsInfinity(advanceSceneSeconds))
        {
            throw new ArgumentOutOfRangeException(nameof(advanceSceneSeconds), "TimeSkip duration must be finite and non-negative.");
        }

        string nextLabel = string.IsNullOrWhiteSpace(targetSceneLabel) ? SceneLabel : targetSceneLabel;
        int nextChapter = advanceChapter ? ChapterIndex + 1 : ChapterIndex;

        return this with
        {
            SceneTs = SceneTs + advanceSceneSeconds,
            SceneLabel = nextLabel,
            ChapterIndex = nextChapter
        };
    }
}

/// <summary>
/// Narrative Theatre Scene Clock: advances strictly on committed scene actions or explicit
/// TimeSkipDirective, completely immune to real-world offline WallTs duration.
/// </summary>
public sealed class SceneClock
{
    private SceneClockState _state;

    public SceneClock(double initialSceneTs = 0.0, int initialSceneTurn = 0, string initialSceneLabel = "scene_0", int initialChapter = 1)
    {
        _state = new SceneClockState(initialSceneTs, initialSceneTurn, initialSceneLabel, initialChapter);
    }

    public SceneClockState Current => _state;

    /// <summary>
    /// Advances only when a scene action occurs. WallTs offline gaps never mutate SceneTs.
    /// </summary>
    public SceneClockState AdvanceOnAction(double? explicitSceneTs = null, double defaultStepSeconds = 60.0)
    {
        _state = _state.AdvanceOnSceneAction(explicitSceneTs, defaultStepSeconds);
        return _state;
    }

    /// <summary>
    /// Applies an explicit narrative time skip without consulting real-world wall clock.
    /// </summary>
    public SceneClockState ApplyTimeSkip(TimeSkipDirective directive, bool advanceChapter = false)
    {
        ArgumentNullException.ThrowIfNull(directive);
        _state = _state.AdvanceByTimeSkip(directive.AdvanceSceneSeconds, directive.TargetSceneLabel, advanceChapter);
        return _state;
    }

    /// <summary>
    /// Projects the scene clock for read-only hot-path evaluation without mutating committed state.
    /// </summary>
    public SceneClockState ProjectForTurn(double? contextSceneTs, int contextSceneTurn, double defaultStepSeconds = 60.0)
    {
        double projectedTs = contextSceneTs.HasValue && contextSceneTs.Value >= _state.SceneTs
            ? contextSceneTs.Value
            : _state.SceneTs + Math.Max(0.0, defaultStepSeconds);

        int projectedTurn = Math.Max(_state.SceneTurn + 1, contextSceneTurn);
        return _state with { SceneTs = projectedTs, SceneTurn = projectedTurn };
    }

    public void Restore(SceneClockState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
    }
}
