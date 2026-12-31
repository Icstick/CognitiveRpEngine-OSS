namespace CognitiveRp.Kernel.Abstractions.Concurrency;

/// <summary>H2 Hook: Sync fast-rules + speculative pre-cortex watermark.</summary>
public sealed record TurnCommitWatermark(
    uint CommittedNodeId,
    bool SyncFastRulesApplied,
    bool SpeculativeSandboxHit,
    bool AsyncPreCortexCompleted);
