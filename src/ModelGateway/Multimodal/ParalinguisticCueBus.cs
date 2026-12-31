using System.Buffers;
using System.Runtime.CompilerServices;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Multimodal;
using CognitiveRp.Kernel.Abstractions.Spatial;

namespace CognitiveRp.ModelGateway.Multimodal;

/// <summary>
/// H6 Non-invasive Paralinguistic & Atmosphere Side-Channel:
/// - ComputePreTurnPrior: deterministic smooth spline from 6-dim state + ProximityBand + circadian flag
/// - TapActorStreamAsync: pooled-buffer streaming FSM splitting quoted speech, "……" pauses (450ms + BreathOrSigh),
///   zero-alloc Aho-Corasick ambient cues (AmbientSfx), expression shifts, and SuddenSilenceDuck (-18dB).
/// </summary>
public sealed class ParalinguisticCueBus : IParalinguisticCueBus
{
    private static readonly AcAutomaton CueAutomaton = BuildCueAutomaton();

    public ProsodyAndExpressionPrior ComputePreTurnPrior(
        ReadOnlySpan<float> stateVec,
        ProximityBand proximity,
        string circadianFlag)
    {
        float closeness = stateVec.Length > 0 ? Math.Clamp(stateVec[0], 0f, 100f) : 68f;
        float barrier = stateVec.Length > 1 ? Math.Clamp(stateVec[1], 0f, 100f) : 35f;
        float warmth = stateVec.Length > 2 ? Math.Clamp(stateVec[2], 0f, 100f) : 58f;
        float energy = stateVec.Length > 3 ? Math.Clamp(stateVec[3], 0f, 100f) : 72f;
        float lingering = stateVec.Length > 4 ? Math.Clamp(stateVec[4], 0f, 100f) : 15f;
        float fluster = stateVec.Length > 5 ? Math.Clamp(stateVec[5], 0f, 100f) : 10f;

        float closenessN = SmoothStep(0f, 100f, closeness);
        float barrierN = SmoothStep(0f, 100f, barrier);
        float warmthN = SmoothStep(0f, 100f, warmth);
        float energyN = SmoothStep(0f, 100f, energy);
        float lingeringN = SmoothStep(0f, 100f, lingering);
        float flusterN = SmoothStep(0f, 100f, fluster);

        float proxIntimacy = proximity switch
        {
            ProximityBand.ContactOrEmbrace => 1.0f,
            ProximityBand.IntimateSubMeter => 0.72f,
            ProximityBand.Conversational => 0.30f,
            ProximityBand.AcrossSpace => 0.05f,
            ProximityBand.OccludedSubZone => 0.0f,
            _ => 0.30f
        };

        float circadianRateDelta = circadianFlag switch
        {
            "body_sleeping" => -0.18f,
            "drowsy_adenosine" => -0.12f,
            "morning_groggy" => -0.09f,
            "caffeine_alert" => 0.07f,
            _ => 0.0f
        };

        float circadianBreathDelta = circadianFlag switch
        {
            "body_sleeping" => 0.16f,
            "drowsy_adenosine" => 0.10f,
            "morning_groggy" => 0.06f,
            _ => 0.0f
        };

        float speakingRateScale = Math.Clamp(
            0.88f + (energyN - 0.5f) * 0.22f + flusterN * 0.10f - proxIntimacy * 0.08f + circadianRateDelta,
            0.72f,
            1.25f);

        float breathinessAndTremor = Math.Clamp(
            flusterN * 0.48f + lingeringN * 0.22f + proxIntimacy * 0.22f + (1f - energyN) * 0.12f + circadianBreathDelta,
            0.0f,
            1.0f);

        float vocalWarmthBias = Math.Clamp(
            (warmthN - 0.45f) * 1.15f + (closenessN - 0.5f) * 0.55f - barrierN * 0.65f + proxIntimacy * 0.25f,
            -1.0f,
            1.0f);

        string gazeAndBlush = (flusterN, barrierN, proxIntimacy, energyN, circadianFlag) switch
        {
            (_, _, _, _, "body_sleeping" or "drowsy_adenosine") when energyN < 0.35f => "drowsy_half_lidded",
            ( >= 0.55f, _, >= 0.70f, _, _) => "averted_blush_close",
            ( >= 0.45f, _, _, _, _) => "averted_blush",
            (_, >= 0.60f, _, _, _) => "guarded_side_glance",
            (_, <= 0.35f, >= 0.70f, _, _) when vocalWarmthBias >= 0.25f => "intimate_soft_gaze",
            (_, _, _, _, _) when vocalWarmthBias >= 0.15f => "soft_eye_contact",
            _ => "steady_calm"
        };

        string styleCue = (breathinessAndTremor, vocalWarmthBias, speakingRateScale, circadianFlag) switch
        {
            (_, _, _, "body_sleeping" or "drowsy_adenosine") when speakingRateScale < 0.86f => "drowsy_soft_slow",
            ( >= 0.55f, >= 0.20f, _, _) => "flustered_breathy_warm",
            ( >= 0.55f, _, _, _) => "tremor_breathy_close",
            (_, <= -0.25f, _, _) => "guarded_restrained",
            (_, >= 0.30f, <= 0.94f, _) => "whisper_warm_intimate",
            _ => "steady_conversational"
        };

        return new ProsodyAndExpressionPrior(
            SpeakingRateScale: MathF.Round(speakingRateScale, 4),
            BreathinessAndTremor: MathF.Round(breathinessAndTremor, 4),
            VocalWarmthBias: MathF.Round(vocalWarmthBias, 4),
            BaseGazeAndBlushState: gazeAndBlush,
            FreestyleTtsStyleCue: styleCue);
    }

    public async IAsyncEnumerable<MultimodalStreamEvent> TapActorStreamAsync(
        IAsyncEnumerable<ActorStreamChunk> rawTextStream,
        ProsodyAndExpressionPrior prior,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rawTextStream);

        char[] speechBuf = ArrayPool<char>.Shared.Rent(512);
        int speechLen = 0;
        int speechStartOffset = 0;
        char activeClosingQuote = '\0';

        int acState = 0;
        int ellipsisCount = 0;
        int ellipsisStartOffset = 0;
        int dotCount = 0;
        int dotStartOffset = 0;
        int totalOffset = 0;
        var pendingEvents = new List<MultimodalStreamEvent>(8);

        try
        {
            await foreach (var chunk in rawTextStream.WithCancellation(ct).ConfigureAwait(false))
            {
                string delta = chunk.DeltaText;
                if (!string.IsNullOrEmpty(delta))
                {
                    for (int i = 0; i < delta.Length; i++)
                    {
                        char c = delta[i];
                        int charOffset = totalOffset++;

                        // 1. Handle Chinese ellipsis "……" and ASCII "..."
                        if (c == '\u2026')
                        {
                            if (dotCount > 0)
                            {
                                dotCount = 0;
                            }

                            if (ellipsisCount == 0)
                            {
                                ellipsisStartOffset = charOffset;
                            }

                            ellipsisCount++;
                            if (ellipsisCount == 2)
                            {
                                EmitEllipsisPause(pendingEvents, prior, ellipsisStartOffset);
                                ellipsisCount = 0;
                            }
                        }
                        else
                        {
                            if (ellipsisCount > 0)
                            {
                                ellipsisCount = 0;
                            }

                            if (c == '.')
                            {
                                if (dotCount == 0)
                                {
                                    dotStartOffset = charOffset;
                                }

                                dotCount++;
                                if (dotCount == 3)
                                {
                                    EmitEllipsisPause(pendingEvents, prior, dotStartOffset);
                                    dotCount = 0;
                                }
                            }
                            else
                            {
                                dotCount = 0;
                            }
                        }

                        // 2. Quoted speech FSM (supports “...”, "...", 「...」)
                        if (activeClosingQuote == '\0')
                        {
                            char? close = c switch
                            {
                                '\u201C' => '\u201D', // “ -> ”
                                '"' => '"',
                                '\u300C' => '\u300D', // 「 -> 」
                                _ => null
                            };

                            if (close is { } closingChar)
                            {
                                activeClosingQuote = closingChar;
                                speechLen = 0;
                                speechStartOffset = charOffset + 1;
                            }
                        }
                        else
                        {
                            if (c == activeClosingQuote)
                            {
                                if (speechLen > 0)
                                {
                                    pendingEvents.Add(new MultimodalStreamEvent(
                                        MultimodalCueKind.SpeechSegment,
                                        new string(speechBuf, 0, speechLen),
                                        speechStartOffset));
                                    speechLen = 0;
                                }

                                activeClosingQuote = '\0';
                            }
                            else
                            {
                                if (speechLen == speechBuf.Length)
                                {
                                    char[] larger = ArrayPool<char>.Shared.Rent(speechBuf.Length * 2);
                                    speechBuf.AsSpan(0, speechLen).CopyTo(larger);
                                    ArrayPool<char>.Shared.Return(speechBuf);
                                    speechBuf = larger;
                                }

                                speechBuf[speechLen++] = c;
                            }
                        }

                        // 3. Zero-allocation Aho-Corasick transition
                        acState = CueAutomaton.Step(acState, c);
                        CueAutomaton.CollectMatches(acState, charOffset, pendingEvents);

                        if (pendingEvents.Count > 0)
                        {
                            for (int e = 0; e < pendingEvents.Count; e++)
                            {
                                yield return pendingEvents[e];
                            }

                            pendingEvents.Clear();
                        }
                    }
                }

                if (chunk.IsCompleted)
                {
                    break;
                }
            }

            if (activeClosingQuote != '\0' && speechLen > 0)
            {
                yield return new MultimodalStreamEvent(
                    MultimodalCueKind.SpeechSegment,
                    new string(speechBuf, 0, speechLen),
                    speechStartOffset);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(speechBuf);
        }
    }

    private static void EmitEllipsisPause(
        List<MultimodalStreamEvent> events,
        ProsodyAndExpressionPrior prior,
        int offset)
    {
        events.Add(new MultimodalStreamEvent(MultimodalCueKind.ProsodicPauseMs, "450", offset));

        string breathCue = prior.BreathinessAndTremor switch
        {
            >= 0.55f => "tremor_breath",
            >= 0.25f => "soft_sigh",
            _ => "light_breath"
        };

        events.Add(new MultimodalStreamEvent(MultimodalCueKind.BreathOrSigh, breathCue, offset));

        if (prior.BreathinessAndTremor >= 0.75f)
        {
            events.Add(new MultimodalStreamEvent(MultimodalCueKind.SuddenSilenceDuck, "-18dB", offset));
        }
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static AcAutomaton BuildCueAutomaton()
    {
        var builder = new AcBuilder();

        // Ambient soundscapes
        builder.Add("雨声", MultimodalCueKind.AmbientSfx, "rain_ambience");
        builder.Add("下雨", MultimodalCueKind.AmbientSfx, "rain_ambience");
        builder.Add("雨滴", MultimodalCueKind.AmbientSfx, "rain_ambience");
        builder.Add("雨点", MultimodalCueKind.AmbientSfx, "rain_ambience");
        builder.Add("雷声", MultimodalCueKind.AmbientSfx, "distant_thunder");
        builder.Add("闷雷", MultimodalCueKind.AmbientSfx, "distant_thunder");
        builder.Add("风铃", MultimodalCueKind.AmbientSfx, "wind_chime");
        builder.Add("风声", MultimodalCueKind.AmbientSfx, "wind_breeze");
        builder.Add("夜风", MultimodalCueKind.AmbientSfx, "wind_breeze");
        builder.Add("钟声", MultimodalCueKind.AmbientSfx, "clock_tick");
        builder.Add("挂钟", MultimodalCueKind.AmbientSfx, "clock_tick");
        builder.Add("滴答", MultimodalCueKind.AmbientSfx, "clock_tick");
        builder.Add("脚步声", MultimodalCueKind.AmbientSfx, "footsteps");
        builder.Add("门响", MultimodalCueKind.AmbientSfx, "door_latch");
        builder.Add("推门", MultimodalCueKind.AmbientSfx, "door_latch");
        builder.Add("关门", MultimodalCueKind.AmbientSfx, "door_latch");
        builder.Add("心跳", MultimodalCueKind.AmbientSfx, "heartbeat_thump");
        builder.Add("水滴", MultimodalCueKind.AmbientSfx, "water_drop");
        builder.Add("瓷杯", MultimodalCueKind.AmbientSfx, "cup_clink");
        builder.Add("杯沿", MultimodalCueKind.AmbientSfx, "cup_clink");

        // High-arousal sudden silence triggers (-18dB ducking)
        builder.Add("陷入死寂", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("空气骤然安静", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("忽然安静", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("骤然寂静", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("屏住呼吸", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("声音戛然而止", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("万籁俱寂", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("鸦雀无声", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("一片死寂", MultimodalCueKind.SuddenSilenceDuck, "-18dB");
        builder.Add("呼吸一滞", MultimodalCueKind.SuddenSilenceDuck, "-18dB");

        // Micro-expression shifts
        builder.Add("耳尖发烫", MultimodalCueKind.ExpressionShift, "blush_ear");
        builder.Add("移开视线", MultimodalCueKind.ExpressionShift, "gaze_avert");
        builder.Add("垂下眼睫", MultimodalCueKind.ExpressionShift, "gaze_lower");
        builder.Add("抬眼看", MultimodalCueKind.ExpressionShift, "gaze_meet");
        builder.Add("咬住下唇", MultimodalCueKind.ExpressionShift, "lip_bite");

        return builder.Build();
    }

    private readonly record struct AcOutput(MultimodalCueKind Kind, string Payload, int PatternLength);

    private sealed class AcBuilder
    {
        private sealed class TempNode
        {
            public readonly Dictionary<char, int> Children = new();
            public readonly List<AcOutput> Outputs = new();
            public int Failure;
        }

        private readonly List<TempNode> _nodes = [new TempNode()];

        public void Add(string pattern, MultimodalCueKind kind, string payload)
        {
            int cur = 0;
            foreach (char c in pattern)
            {
                if (!_nodes[cur].Children.TryGetValue(c, out int next))
                {
                    next = _nodes.Count;
                    _nodes.Add(new TempNode());
                    _nodes[cur].Children[c] = next;
                }

                cur = next;
            }

            _nodes[cur].Outputs.Add(new AcOutput(kind, payload, pattern.Length));
        }

        public AcAutomaton Build()
        {
            var queue = new Queue<int>();
            foreach (int child in _nodes[0].Children.Values)
            {
                _nodes[child].Failure = 0;
                queue.Enqueue(child);
            }

            while (queue.Count > 0)
            {
                int state = queue.Dequeue();
                foreach (var (ch, target) in _nodes[state].Children)
                {
                    queue.Enqueue(target);
                    int fail = _nodes[state].Failure;
                    while (fail != 0 && !_nodes[fail].Children.ContainsKey(ch))
                    {
                        fail = _nodes[fail].Failure;
                    }

                    if (_nodes[fail].Children.TryGetValue(ch, out int failTarget))
                    {
                        fail = failTarget;
                    }

                    _nodes[target].Failure = fail;
                    if (_nodes[fail].Outputs.Count > 0)
                    {
                        _nodes[target].Outputs.AddRange(_nodes[fail].Outputs);
                    }
                }
            }

            var flat = new AcNode[_nodes.Count];
            for (int i = 0; i < _nodes.Count; i++)
            {
                var node = _nodes[i];
                var chars = new char[node.Children.Count];
                var targets = new int[node.Children.Count];
                int idx = 0;
                foreach (var kv in node.Children)
                {
                    chars[idx] = kv.Key;
                    targets[idx] = kv.Value;
                    idx++;
                }

                Array.Sort(chars, targets);
                flat[i] = new AcNode(chars, targets, node.Failure, [.. node.Outputs]);
            }

            return new AcAutomaton(flat);
        }
    }

    private readonly record struct AcNode(char[] EdgeChars, int[] EdgeTargets, int Failure, AcOutput[] Outputs);

    private sealed class AcAutomaton(AcNode[] nodes)
    {
        public int Step(int state, char c)
        {
            while (state != 0 && !TryTransition(state, c, out _))
            {
                state = nodes[state].Failure;
            }

            return TryTransition(state, c, out int next) ? next : 0;
        }

        public void CollectMatches(int state, int endCharOffset, List<MultimodalStreamEvent> output)
        {
            var matches = nodes[state].Outputs;
            for (int i = 0; i < matches.Length; i++)
            {
                var m = matches[i];
                int startOffset = Math.Max(0, endCharOffset - m.PatternLength + 1);
                output.Add(new MultimodalStreamEvent(m.Kind, m.Payload, startOffset));
            }
        }

        private bool TryTransition(int state, char c, out int nextState)
        {
            char[] edges = nodes[state].EdgeChars;
            int idx = Array.BinarySearch(edges, c);
            if (idx >= 0)
            {
                nextState = nodes[state].EdgeTargets[idx];
                return true;
            }

            nextState = 0;
            return false;
        }
    }
}
