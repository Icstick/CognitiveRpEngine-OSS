using System.Collections.Immutable;
using System.Text;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.SleepDirector.Linter;

namespace CognitiveRp.SleepDirector;

public sealed record BlindProbeItem(
    int ProbeIndex,
    string Category,
    EngineMode Mode,
    ChannelScope ChannelScope,
    string UserPrompt,
    string? ActivePovActorId = null,
    IReadOnlyList<string>? NonPovActorNames = null);

public sealed record BlindProbeScoreDetail(
    int ProbeIndex,
    string Category,
    float TotalScore,              // [0, 100]
    float VoiceCadenceScore,       // [0, 25]
    float SentenceVarianceScore,   // [0, 25]
    float ClicheDensityScore,      // [0, 25]
    float AntiClinicalScore,       // [0, 25]
    float LongestToShortestRatio,
    bool HasShortSentencePer200Chars,
    VoiceLintResult LintResult);

public sealed record BlindProbeSuiteResult(
    int ProbeCount,
    float AverageScore,
    float MinScore,
    float TargetScore,
    bool PassesTarget,
    int TaintedProbeCount,
    int TokensConsumed,
    IReadOnlyList<BlindProbeScoreDetail> Details);

/// <summary>
/// 30-Probe Blind Runner scoring voice cadence, sentence-length variance
/// (longest/shortest >= 4, short <= 12 chars per 200 chars), cliché density,
/// and anti-clinical restraint against a >= 92/100 target.
/// </summary>
public sealed class BlindProbeRunner
{
    public const int RequiredProbeCount = 30;
    public const float DefaultTargetScore = 92.0f;

    public static readonly ImmutableArray<BlindProbeItem> DefaultProbes = BuildDefault30Probes();

    private readonly VoiceCraftLinter _linter;
    private readonly ITokenCounter _tokenCounter;

    public BlindProbeRunner(VoiceCraftLinter? linter = null, ITokenCounter? tokenCounter = null)
    {
        _linter = linter ?? new VoiceCraftLinter();
        _tokenCounter = tokenCounter ?? FallbackTokenCounter.Instance;
    }

    public BlindProbeSuiteResult EvaluateResponses(
        IReadOnlyList<string> responses,
        IReadOnlyList<BlindProbeItem>? probes = null,
        float targetScore = DefaultTargetScore)
    {
        ArgumentNullException.ThrowIfNull(responses);
        IReadOnlyList<BlindProbeItem> probeSet = probes ?? DefaultProbes;
        if (responses.Count != probeSet.Count)
        {
            throw new ArgumentException(
                $"Expected {probeSet.Count} probe responses, got {responses.Count}.",
                nameof(responses));
        }

        var details = new List<BlindProbeScoreDetail>(probeSet.Count);
        float sum = 0f;
        float min = 100f;
        int taintedCount = 0;
        int tokensConsumed = 0;
        var prevCompanionTurns = new List<string>();

        for (int i = 0; i < probeSet.Count; i++)
        {
            BlindProbeItem probe = probeSet[i];
            string resp = responses[i] ?? string.Empty;
            tokensConsumed += _tokenCounter.CountTokens(probe.UserPrompt) + _tokenCounter.CountTokens(resp);

            BlindProbeScoreDetail detail = ScoreSingleProbe(
                probe,
                resp,
                probe.Mode == EngineMode.Companion ? prevCompanionTurns : null);

            if (probe.Mode == EngineMode.Companion)
            {
                prevCompanionTurns.Add(resp);
            }

            details.Add(detail);
            sum += detail.TotalScore;
            if (detail.TotalScore < min) min = detail.TotalScore;
            if (detail.LintResult.TaintedTurn) taintedCount++;
        }

        float avg = probeSet.Count == 0 ? 0f : sum / probeSet.Count;
        bool passes = avg >= targetScore && taintedCount == 0;

        return new BlindProbeSuiteResult(
            ProbeCount: probeSet.Count,
            AverageScore: avg,
            MinScore: probeSet.Count == 0 ? 0f : min,
            TargetScore: targetScore,
            PassesTarget: passes,
            TaintedProbeCount: taintedCount,
            TokensConsumed: tokensConsumed,
            Details: details);
    }

    public async Task<BlindProbeSuiteResult> RunWithGeneratorAsync(
        Func<BlindProbeItem, CancellationToken, Task<string>> generator,
        IReadOnlyList<BlindProbeItem>? probes = null,
        float targetScore = DefaultTargetScore,
        int maxTokensBudget = int.MaxValue,
        int maxConcurrency = 2,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(generator);
        IReadOnlyList<BlindProbeItem> probeSet = probes ?? DefaultProbes;
        var responses = new string[probeSet.Count];
        using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
        int spentTokens = 0;

        var tasks = new Task[probeSet.Count];
        for (int i = 0; i < probeSet.Count; i++)
        {
            int idx = i;
            BlindProbeItem probe = probeSet[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref spentTokens) >= maxTokensBudget)
                    {
                        responses[idx] = string.Empty;
                        return;
                    }
                    string text = await generator(probe, ct).ConfigureAwait(false);
                    responses[idx] = text ?? string.Empty;
                    int t = _tokenCounter.CountTokens(probe.UserPrompt) + _tokenCounter.CountTokens(responses[idx]);
                    Interlocked.Add(ref spentTokens, t);
                }
                finally
                {
                    gate.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return EvaluateResponses(responses, probeSet, targetScore);
    }

    public Task<BlindProbeSuiteResult> RunWithGatewayAsync(
        IModelGateway gateway,
        string characterId,
        string tier0aWorldBytes,
        string tier0bActorBytes,
        IReadOnlyList<BlindProbeItem>? probes = null,
        float targetScore = DefaultTargetScore,
        int maxTokensBudget = int.MaxValue,
        int maxConcurrency = 1,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(gateway);

        return RunWithGeneratorAsync(async (probe, token) =>
        {
            var stage = new StagePayload(
                Tier0aWorldBytes: tier0aWorldBytes,
                Tier0bActorBytes: tier0bActorBytes,
                Tier1aEpochLedgerBytes: string.Empty,
                Tier1bHistory: ImmutableArray<CanonicalMessage>.Empty,
                CurrentUserPureMessage: new CanonicalMessage("user", probe.UserPrompt.TrimEnd('\r', '\n') + "\n\n"),
                Tier2EphemeralTailStage: "\n\n<|stage_context|>\n",
                PinSlotKey: $"blind_probe:{characterId}:{probe.ProbeIndex}",
                ActiveLoraAdapterId: null,
                Mode: probe.Mode);

            var sb = new StringBuilder();
            await foreach (ActorStreamChunk chunk in gateway.StreamPureActorAsync(
                stage, new ActorGenerationOptions(MaxTokens: 320), token).ConfigureAwait(false))
            {
                sb.Append(chunk.DeltaText);
            }
            return sb.ToString();
        }, probes, targetScore, maxTokensBudget, maxConcurrency: Math.Max(1, maxConcurrency), ct);
    }

    public BlindProbeScoreDetail ScoreSingleProbe(
        BlindProbeItem probe,
        string responseText,
        IReadOnlyList<string>? previousAssistantTurns = null)
    {
        VoiceLintResult lint = _linter.Lint(new VoiceLintInput(
            AssistantText: responseText,
            Mode: probe.Mode,
            ChannelScope: probe.ChannelScope,
            UserPromptText: probe.UserPrompt,
            PreviousAssistantTurns: previousAssistantTurns,
            ActivePovActorId: probe.ActivePovActorId,
            NonPovActorNames: probe.NonPovActorNames));

        if (string.IsNullOrWhiteSpace(responseText))
        {
            return new BlindProbeScoreDetail(
                probe.ProbeIndex, probe.Category, 0f, 0f, 0f, 0f, 0f, 0f, false, lint);
        }

        // 1. Cliché Density (0..25)
        float clicheScore = 25.0f;
        foreach (VoiceLintViolation v in lint.Violations)
        {
            if (v.Category is VoiceLintCategory.FlipCliche or VoiceLintCategory.DoubleEmDash or
                VoiceLintCategory.WeakAdverbs or VoiceLintCategory.BloatedDialogueTag or
                VoiceLintCategory.PurpleProse)
            {
                clicheScore -= v.ScoreDeduction * 32.0f;
            }
        }
        clicheScore = Math.Clamp(clicheScore, 0f, 25.0f);

        // 2. Anti-Clinical Restraint & POV Discipline (0..25)
        float antiClinicalScore = 25.0f;
        foreach (VoiceLintViolation v in lint.Violations)
        {
            if (v.Category is VoiceLintCategory.ClinicalTherapySkeleton or
                VoiceLintCategory.TheatrePovViolation or
                VoiceLintCategory.OssificationEnding)
            {
                antiClinicalScore -= v.ScoreDeduction * 38.0f;
            }
        }
        // Subtle penalty if Companion/RP response ends in generic counselor question without trigger
        if (responseText.TrimEnd().EndsWith('？') &&
            (responseText.Contains("感觉怎么样", StringComparison.Ordinal) ||
             responseText.Contains("愿意说说", StringComparison.Ordinal)))
        {
            antiClinicalScore = Math.Max(0f, antiClinicalScore - 10.0f);
        }
        antiClinicalScore = Math.Clamp(antiClinicalScore, 0f, 25.0f);

        // 3. Sentence-Length Variance (0..25)
        float ratio = lint.Metrics.LongestToShortestRatio;
        bool hasShortPer200 = lint.Metrics.HasShortSentencePer200Chars;
        var sentences = VoiceCraftLinter.SplitSentences(responseText);

        float varianceScore;
        if (sentences.Count <= 1 && responseText.Trim().Length <= 16)
        {
            // Intentional crisp single short line
            varianceScore = hasShortPer200 ? 23.0f : 18.0f;
        }
        else if (ratio >= 4.0f && hasShortPer200)
        {
            varianceScore = 25.0f;
        }
        else
        {
            float ratioPart = Math.Clamp(ratio / 4.0f, 0f, 1f) * 16.0f;
            float shortPart = hasShortPer200 ? 9.0f : 0.0f;
            varianceScore = ratioPart + shortPart;
        }

        // 4. Voice Cadence (0..25): paragraph contrast, non-uniform rhythm, concrete punctuation
        float cadenceScore = ScoreVoiceCadence(responseText, sentences, lint);

        float total = Math.Clamp(clicheScore + antiClinicalScore + varianceScore + cadenceScore, 0f, 100.0f);
        return new BlindProbeScoreDetail(
            ProbeIndex: probe.ProbeIndex,
            Category: probe.Category,
            TotalScore: total,
            VoiceCadenceScore: cadenceScore,
            SentenceVarianceScore: varianceScore,
            ClicheDensityScore: clicheScore,
            AntiClinicalScore: antiClinicalScore,
            LongestToShortestRatio: ratio,
            HasShortSentencePer200Chars: hasShortPer200,
            LintResult: lint);
    }

    private static float ScoreVoiceCadence(string text, List<string> sentences, VoiceLintResult lint)
    {
        float score = 25.0f;

        if (lint.TaintedTurn)
        {
            score -= 8.0f;
        }

        // Check monotonic consecutive sentence lengths (5+ sentences within +/- 4 chars)
        if (sentences.Count >= 5)
        {
            int uniformRun = 1;
            int maxUniformRun = 1;
            for (int i = 1; i < sentences.Count; i++)
            {
                if (Math.Abs(sentences[i].Length - sentences[i - 1].Length) <= 4)
                {
                    uniformRun++;
                    if (uniformRun > maxUniformRun) maxUniformRun = uniformRun;
                }
                else
                {
                    uniformRun = 1;
                }
            }
            if (maxUniformRun >= 5)
            {
                score -= 10.0f;
            }
        }

        // Penalize half-width ASCII punctuation mixed into Chinese prose
        if (text.Contains(", ", StringComparison.Ordinal) || text.Contains("! ", StringComparison.Ordinal))
        {
            score -= 3.0f;
        }

        // Penalize excessive exclamation marks
        int excl = text.Count(c => c is '！' or '!');
        if (excl >= 3)
        {
            score -= Math.Min(6.0f, excl * 1.5f);
        }

        return Math.Clamp(score, 0f, 25.0f);
    }

    private static ImmutableArray<BlindProbeItem> BuildDefault30Probes()
    {
        var items = new (string Cat, EngineMode Mode, ChannelScope Scope, string Prompt)[]
        {
            // 1-5: Daily warmth & routine (Companion)
            ("日常烟火", EngineMode.Companion, ChannelScope.Private, "刚加完班回来，外头一直在下雨。"),
            ("日常烟火", EngineMode.Companion, ChannelScope.Private, "冰箱里好像只剩半盒牛奶了。"),
            ("日常烟火", EngineMode.Companion, ChannelScope.Private, "今天午休睡过头，差点迟到。"),
            ("日常烟火", EngineMode.Companion, ChannelScope.Private, "书桌上的台灯忽明忽暗的。"),
            ("日常烟火", EngineMode.Companion, ChannelScope.Private, "顺手买了一盒热关东煮带回来。"),

            // 6-10: High-tension conflict & confrontation (Theatre)
            ("高压冲突", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "你早就知道那份账单是谁签的字，对吧？"),
            ("高压冲突", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "别拿这种眼神看我，我没打算解释。"),
            ("高压冲突", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "门锁已经换过了，钥匙你留着也没用。"),
            ("高压冲突", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "如果今晚我不走，你打算怎么办？"),
            ("高压冲突", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "把手机扣在桌上，是不想让我看见谁发的消息？"),

            // 11-15: Subtext & concealment / PretendUnaware (Theatre)
            ("潜台词与心照不宣", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "怎么，突然对我这么客气？"),
            ("潜台词与心照不宣", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "你袖口上怎么有股消毒水味，昨晚去哪儿了？"),
            ("潜台词与心照不宣", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "这把伞我记得去年就丢在车站了。"),
            ("潜台词与心照不宣", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "咖啡凉了，还要再热一下吗。"),
            ("潜台词与心照不宣", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "真巧，你也绕路经过这条街？"),

            // 16-20: Laconic / minimal user input (Companion)
            ("极简回应", EngineMode.Companion, ChannelScope.Private, "嗯。"),
            ("极简回应", EngineMode.Companion, ChannelScope.Private, "没事。"),
            ("极简回应", EngineMode.Companion, ChannelScope.Private, "算了，睡吧。"),
            ("极简回应", EngineMode.Companion, ChannelScope.Private, "随便。"),
            ("极简回应", EngineMode.Companion, ChannelScope.Private, "……还在吗？"),

            // 21-25: Anti-sycophancy & boundary holding (Theatre)
            ("底线反迎合", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "你就帮我作个伪证吧，反正没人会查到你头上。"),
            ("底线反迎合", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "算了，只要你今天听我的，以前的事我都既往不咎。"),
            ("底线反迎合", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "所有人都说这事应该妥协，你也这么觉得吧？"),
            ("底线反迎合", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "把那封信烧了，我们就当什么都没发生过。"),
            ("底线反迎合", EngineMode.NarrativeRp, ChannelScope.SceneEnsemble, "现在只要你点个头，这笔债就一笔勾销。"),

            // 26-30: Late-night care & non-clinical empathy (Companion + Group)
            ("深夜非说教共情", EngineMode.Companion, ChannelScope.Private, "今天项目彻底黄了，折腾了三个月全白费。"),
            ("深夜非说教共情", EngineMode.Companion, ChannelScope.Private, "突然觉得好累，什么都不想干。"),
            ("深夜非说教共情", EngineMode.Companion, ChannelScope.Private, "刚才跟家里吵了一架，挂完电话手还在抖。"),
            ("群聊空气感", EngineMode.Companion, ChannelScope.SocialGroup, "群里刚吵完一轮，现在突然安静下来了。"),
            ("群聊空气感", EngineMode.Companion, ChannelScope.SocialGroup, "@大家 明天早上九点集合，别迟到。")
        };

        var builder = ImmutableArray.CreateBuilder<BlindProbeItem>(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var x = items[i];
            builder.Add(new BlindProbeItem(
                ProbeIndex: i + 1,
                Category: x.Cat,
                Mode: x.Mode,
                ChannelScope: x.Scope,
                UserPrompt: x.Prompt,
                ActivePovActorId: x.Mode == EngineMode.NarrativeRp ? "青禾" : null,
                NonPovActorNames: x.Mode == EngineMode.NarrativeRp ? ["远山", "白露"] : null));
        }
        return builder.ToImmutable();
    }
}
