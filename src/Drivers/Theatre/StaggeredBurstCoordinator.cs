using System.Collections.Immutable;
using System.Text;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Spatial;

namespace CognitiveRp.Drivers.Theatre;

public enum WorldMutationLease : byte
{
    Exclusive = 0,
    InPlaceMicroReaction = 1
}

public enum StaggeredClauseFallbackKind : byte
{
    None = 0,
    FirstClauseWithinTimeout = 1,
    PartialClauseObservableTrace = 2,
    SpatialPostureFallback = 3
}

public sealed record BurstActorOutput(
    string ActorId,
    WorldMutationLease Lease,
    string FullText,
    int MaxTokensApplied,
    int CompletionTokens);

public sealed record StaggeredBurstResult(
    bool UsedDualBurst,
    BurstActorOutput Primary,
    BurstActorOutput? Secondary,
    StaggeredClauseFallbackKind FallbackKind,
    bool FirstClauseTimedOut,
    string? InjectedActor2Tier2P0Cue);

/// <summary>
/// Coordinates single-actor fast path (1 RTT) and Top-2 Staggered Parallel Shock Burst:
/// - Actor 1 holds WorldMutationLease.Exclusive.
/// - Waits for Actor 1's first clause (。/；/!/！/?/？/\n) up to 300ms timeout.
/// - On clause arrival or 300ms timeout fallback (partial clause >= 8 chars as observable_trace,
///   or SceneSpatialFrameRow posture/intent cue), injects visible anchor into Actor 2's Tier-2 P0
///   with WorldMutationLease.InPlaceMicroReaction (max_tokens &lt;= 90, zero prop/door/exit mutations)
///   and executes Actor 2 concurrently with Actor 1's remainder.
/// </summary>
public sealed class StaggeredBurstCoordinator
{
    public const int HardMaxSecondaryTokens = 90;
    private const int MinPartialClauseChars = 8;

    private static readonly char[] ClauseTerminators = ['。', '；', '!', '！', '?', '？', '\n'];

    private readonly int _clauseTimeoutMs;

    public StaggeredBurstCoordinator(int clauseTimeoutMs = 300)
    {
        _clauseTimeoutMs = Math.Max(1, clauseTimeoutMs);
    }

    public async Task<StaggeredBurstResult> ExecuteSingleAsync(
        string actorId,
        Func<WorldMutationLease, int, CancellationToken, IAsyncEnumerable<ActorStreamChunk>> streamFactory,
        int maxTokens = 512,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(streamFactory);

        (string text, int completionTokens) = await CollectStreamAsync(
            streamFactory(WorldMutationLease.Exclusive, maxTokens, ct),
            ct).ConfigureAwait(false);

        return new StaggeredBurstResult(
            UsedDualBurst: false,
            Primary: new BurstActorOutput(actorId, WorldMutationLease.Exclusive, text, maxTokens, completionTokens),
            Secondary: null,
            FallbackKind: StaggeredClauseFallbackKind.None,
            FirstClauseTimedOut: false,
            InjectedActor2Tier2P0Cue: null);
    }

    public async Task<StaggeredBurstResult> ExecuteStaggeredDualBurstAsync(
        string actor1Id,
        string actor2Id,
        Func<string, WorldMutationLease, int, string?, CancellationToken, IAsyncEnumerable<ActorStreamChunk>> actorStreamFactory,
        SceneSpatialFrameRow? spatialFrame = null,
        int actor1MaxTokens = 512,
        int? requestedSecondaryMaxTokens = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actorStreamFactory);

        int effectiveSecondaryMax = Math.Clamp(
            requestedSecondaryMaxTokens ?? HardMaxSecondaryTokens,
            1,
            HardMaxSecondaryTokens);

        var actor1Buffer = new StringBuilder(256);
        var bufferLock = new object();
        var firstClauseTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start Actor 1 immediately with WorldMutationLease.Exclusive and stream asynchronously
        Task<(string Text, int CompletionTokens)> actor1Task = Task.Run(async () =>
        {
            int completionTokens = 0;
            await foreach (ActorStreamChunk chunk in actorStreamFactory(
                actor1Id,
                WorldMutationLease.Exclusive,
                actor1MaxTokens,
                null,
                ct).ConfigureAwait(false))
            {
                if (chunk.CompletionTokens > 0)
                {
                    completionTokens = chunk.CompletionTokens;
                }

                if (!string.IsNullOrEmpty(chunk.DeltaText))
                {
                    string? completedClause = null;
                    lock (bufferLock)
                    {
                        actor1Buffer.Append(chunk.DeltaText);
                        if (!firstClauseTcs.Task.IsCompleted)
                        {
                            string current = actor1Buffer.ToString();
                            int idx = current.IndexOfAny(ClauseTerminators);
                            if (idx >= 0)
                            {
                                completedClause = current[..(idx + 1)].Trim();
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(completedClause))
                    {
                        firstClauseTcs.TrySetResult(completedClause);
                    }
                }
            }

            string finalText;
            lock (bufferLock)
            {
                finalText = actor1Buffer.ToString();
            }

            firstClauseTcs.TrySetResult(finalText.Trim());
            return (finalText, completionTokens);
        }, ct);

        // Wait for Actor 1's first clause up to _clauseTimeoutMs (default 300ms)
        bool timedOut = false;
        string? clauseWithinTimeout = null;
        try
        {
            clauseWithinTimeout = await firstClauseTcs.Task
                .WaitAsync(TimeSpan.FromMilliseconds(_clauseTimeoutMs), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            timedOut = true;
        }

        string partialSnapshot;
        lock (bufferLock)
        {
            partialSnapshot = actor1Buffer.ToString().Trim();
        }

        (StaggeredClauseFallbackKind fallbackKind, string actor2Tier2P0Cue) = BuildActor2AnchorCue(
            actor1Id,
            timedOut,
            clauseWithinTimeout,
            partialSnapshot,
            spatialFrame);

        // Launch Actor 2 concurrently while Actor 1 finishes remaining clauses
        Task<(string Text, int CompletionTokens)> actor2Task = CollectStreamAsync(
            actorStreamFactory(
                actor2Id,
                WorldMutationLease.InPlaceMicroReaction,
                effectiveSecondaryMax,
                actor2Tier2P0Cue,
                ct),
            ct);

        await Task.WhenAll(actor1Task, actor2Task).ConfigureAwait(false);

        (string actor1Full, int completionTokens1) = await actor1Task.ConfigureAwait(false);
        (string actor2Full, int completionTokens2) = await actor2Task.ConfigureAwait(false);

        return new StaggeredBurstResult(
            UsedDualBurst: true,
            Primary: new BurstActorOutput(actor1Id, WorldMutationLease.Exclusive, actor1Full, actor1MaxTokens, completionTokens1),
            Secondary: new BurstActorOutput(actor2Id, WorldMutationLease.InPlaceMicroReaction, actor2Full, effectiveSecondaryMax, completionTokens2),
            FallbackKind: fallbackKind,
            FirstClauseTimedOut: timedOut,
            InjectedActor2Tier2P0Cue: actor2Tier2P0Cue);
    }

    public static (StaggeredClauseFallbackKind Kind, string Cue) BuildActor2AnchorCue(
        string actor1Id,
        bool timedOut,
        string? firstClause,
        string partialSnapshot,
        SceneSpatialFrameRow? spatialFrame)
    {
        const string leaseConstraint = "（仅作原地微反应，max_tokens<=90，禁止改动场景道具、开关门或退场）";

        if (!timedOut && !string.IsNullOrWhiteSpace(firstClause))
        {
            string visibleClause = firstClause.Length <= 80 ? firstClause : firstClause[..80];
            return (
                StaggeredClauseFallbackKind.FirstClauseWithinTimeout,
                $"【同拍瞬时锚点】{actor1Id}首句先动：「{visibleClause}」{leaseConstraint}");
        }

        string trimmedPartial = partialSnapshot.Trim();
        if (trimmedPartial.Length >= MinPartialClauseChars)
        {
            string clipped = trimmedPartial.Length <= 64 ? trimmedPartial : trimmedPartial[..64];
            return (
                StaggeredClauseFallbackKind.PartialClauseObservableTrace,
                $"【瞬时观测(observable_trace)】{actor1Id}动作未落：「{clipped}……」{leaseConstraint}");
        }

        string postureCue = ExtractPostureIntentCue(actor1Id, spatialFrame);
        return (
            StaggeredClauseFallbackKind.SpatialPostureFallback,
            $"【瞬时观测(空间姿态)】{postureCue}{leaseConstraint}");
    }

    private static string ExtractPostureIntentCue(string actor1Id, SceneSpatialFrameRow? spatialFrame)
    {
        if (spatialFrame is not null && !spatialFrame.CastBodies.IsDefaultOrEmpty)
        {
            foreach (ActorEmbodimentState body in spatialFrame.CastBodies)
            {
                if (string.Equals(body.ActorId, actor1Id, StringComparison.Ordinal))
                {
                    string posture = body.Posture switch
                    {
                        PostureKind.Standing => "站立",
                        PostureKind.Seated => "就坐",
                        PostureKind.Leaning => "倚靠",
                        PostureKind.Lying => "躺卧",
                        PostureKind.KneelingOrCrouched => "蹲伏",
                        PostureKind.ConfinedSeat => "局促就坐",
                        _ => "在场"
                    };
                    string zone = string.IsNullOrWhiteSpace(body.SubZoneId) ? "原位" : body.SubZoneId;
                    string held = !string.IsNullOrWhiteSpace(body.HeldRight)
                        ? $"，右手握着{body.HeldRight}"
                        : !string.IsNullOrWhiteSpace(body.HeldLeft)
                            ? $"，左手拿着{body.HeldLeft}"
                            : string.Empty;
                    return $"{actor1Id}处于{zone}·{posture}{held}，气息与重心骤变";
                }
            }
        }

        return $"{actor1Id}原地重心骤变、神色微沉";
    }

    private static async Task<(string Text, int CompletionTokens)> CollectStreamAsync(
        IAsyncEnumerable<ActorStreamChunk> stream,
        CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        int completionTokens = 0;

        await foreach (ActorStreamChunk chunk in stream.WithCancellation(ct).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(chunk.DeltaText))
            {
                sb.Append(chunk.DeltaText);
            }

            if (chunk.CompletionTokens > 0)
            {
                completionTokens = chunk.CompletionTokens;
            }
        }

        return (sb.ToString(), completionTokens);
    }
}
