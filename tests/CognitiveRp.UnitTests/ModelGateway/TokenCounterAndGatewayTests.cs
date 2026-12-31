using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Multimodal;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.ModelGateway.Multimodal;
using CognitiveRp.ModelGateway.Process;
using CognitiveRp.ModelGateway.Tokenizers;
using Xunit;

namespace CognitiveRp.UnitTests.ModelGateway;

public sealed class TokenCounterAndGatewayTests
{
    private static string BuildHfTokenizerJson(bool arrayMerges)
    {
        object mergesObj = arrayMerges
            ? new[] { new[] { "h", "e" }, new[] { "he", "l" }, new[] { "hel", "l" }, new[] { "hell", "o" } }
            : (object)new[] { "h e", "he l", "hel l", "hell o" };

        return JsonSerializer.Serialize(new
        {
            normalizer = new { type = "NFC" },
            pre_tokenizer = new { type = "ByteLevel", add_prefix_space = false },
            added_tokens = new[]
            {
                new { id = 100, content = "<|stage_context|>", special = true }
            },
            model = new
            {
                type = "BPE",
                vocab = new Dictionary<string, int>
                {
                    ["h"] = 0,
                    ["e"] = 1,
                    ["l"] = 2,
                    ["o"] = 3,
                    ["he"] = 4,
                    ["hel"] = 5,
                    ["hell"] = 6,
                    ["hello"] = 7,
                    ["Ċ"] = 8, // ByteLevel representation of '\n'
                    ["<|stage_context|>"] = 100
                },
                merges = mergesObj
            }
        });
    }

    private static byte[] BuildSyntheticGgufBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        static void WriteGgufString(BinaryWriter w, string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            w.Write((ulong)b.Length);
            w.Write(b);
        }

        // GGUF header: magic "GGUF", version 3, tensor_count 0, metadata_kv_count 3
        bw.Write(Encoding.ASCII.GetBytes("GGUF"));
        bw.Write(3u);
        bw.Write(0ul);
        bw.Write(3ul);

        // 1. tokenizer.ggml.model = "gpt2" (string = 8)
        WriteGgufString(bw, "tokenizer.ggml.model");
        bw.Write(8u);
        WriteGgufString(bw, "gpt2");

        // 2. tokenizer.ggml.tokens = ["a", "b", "ab", "c"] (array = 9, elem type string = 8)
        WriteGgufString(bw, "tokenizer.ggml.tokens");
        bw.Write(9u);
        bw.Write(8u);
        bw.Write(4ul);
        foreach (var tok in new[] { "a", "b", "ab", "c" })
        {
            WriteGgufString(bw, tok);
        }

        // 3. tokenizer.ggml.merges = ["a b"] (array = 9, elem type string = 8)
        WriteGgufString(bw, "tokenizer.ggml.merges");
        bw.Write(9u);
        bw.Write(8u);
        bw.Write(1ul);
        WriteGgufString(bw, "a b");

        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void HfBpeTokenizer_SupportsLegacyStringAndArrayMerges_AndVerifiesBoundaryNoMerge()
    {
        var legacyTok = HfBpeTokenizer.FromJson(BuildHfTokenizerJson(arrayMerges: false));
        var arrayTok = HfBpeTokenizer.FromJson(BuildHfTokenizerJson(arrayMerges: true));

        Assert.Equal(4, legacyTok.MergeCount);
        Assert.Equal(4, arrayTok.MergeCount);

        var idsLegacy = legacyTok.Encode("hello");
        var idsArray = arrayTok.Encode("hello");
        Assert.Equal(idsLegacy, idsArray);
        Assert.Single(idsArray); // merged to "hello" token 7

        Assert.True(legacyTok.AssertNoBoundaryMerge("hello\n\n", "<|stage_context|>\nhi"));
        Assert.True(arrayTok.AssertNoBoundaryMerge("hello\n\n", "<|stage_context|>\nhi"));
    }

    [Fact]
    public void GgufTokenizer_AndCompositeFallback_WorkOffline()
    {
        using var ms = new MemoryStream(BuildSyntheticGgufBytes());
        var gguf = GgufTokenizer.FromStream(ms);
        Assert.Equal("gpt2", gguf.ModelType);
        Assert.Equal(4, gguf.VocabSize);
        Assert.Equal(1, gguf.MergeCount);
        Assert.True(gguf.CountTokens("ab c") > 0);
        Assert.True(gguf.AssertNoBoundaryMerge("ab\n\n", "c"));

        var composite = new CompositeTokenCounter(gguf: gguf);
        Assert.True(composite.CountTokens("ab c") > 0);

        var fallbackOnly = new CompositeTokenCounter();
        Assert.Equal(3, fallbackOnly.ActiveTier);
        Assert.True(fallbackOnly.CountTokens("你好世界") >= 4);
        Assert.True(fallbackOnly.AssertNoBoundaryMerge("hello\n\n", "---\nworld"));
    }

    private sealed class StubLlamaHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(string Method, string Path, string Body)> Requests { get; } = new();
        public TaskCompletionSource PreCortexStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool PreCortexWasCancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            var path = request.RequestUri?.PathAndQuery ?? string.Empty;
            Requests.Enqueue((request.Method.Method, path, body));

            if (path.Contains("/slots/", StringComparison.OrdinalIgnoreCase) && path.Contains("action=erase", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id_slot":0,"n_erased":128}""", Encoding.UTF8, "application/json")
                };
            }

            // Detect PreCortex non-streaming call (stream: false)
            if (body.Contains("\"stream\":false", StringComparison.OrdinalIgnoreCase))
            {
                PreCortexStarted.TrySetResult();
                try
                {
                    await Task.Delay(5000, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    PreCortexWasCancelled = true;
                    throw;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"pc","choices":[{"index":0,"message":{"role":"assistant","content":"{\"ok\":true}"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
                };
            }

            // Streaming SSE response for Pure Actor
            var sse = "data: {\"id\":\"1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"你好。\"}}]}\n\n" +
                      "data: {\"id\":\"1\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":3,\"total_tokens\":103,\"prompt_cache_hit_tokens\":95}}\n\n" +
                      "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public async Task LlamaCppSlotAdapter_ManagesLruSlots_ErasesOnEviction_AndPreemptsPreCortex()
    {
        var handler = new StubLlamaHandler();
        using var httpClient = new HttpClient(handler);
        var options = new LlamaCppSlotOptions
        {
            BaseUrl = new Uri("http://127.0.0.1:18080"),
            ActorSlotIds = [0, 1],
            PreCortexSlotId = 2,
        };
        using var adapter = new LlamaCppSlotAdapter(options, httpClient);

        static StagePayload MakeStage(string pinKey) => new(
            "world", "actor", "epoch",
            ImmutableArray<CanonicalMessage>.Empty,
            new CanonicalMessage("user", "hi\n\n"),
            "---",
            pinKey);

        // Pin actor A -> slot 0, actor B -> slot 1 (0 erases)
        await foreach (var _ in adapter.StreamPureActorAsync(MakeStage("s1:A:loraA"), new ActorGenerationOptions(), CancellationToken.None)) { }
        await foreach (var _ in adapter.StreamPureActorAsync(MakeStage("s1:B:loraB"), new ActorGenerationOptions(), CancellationToken.None)) { }
        Assert.Equal(0, adapter.EraseCount);

        // Reusing A hits cache -> still 0 erases
        await foreach (var _ in adapter.StreamPureActorAsync(MakeStage("s1:A:loraA"), new ActorGenerationOptions(), CancellationToken.None)) { }
        Assert.Equal(0, adapter.EraseCount);

        // Introducing 3rd actor C evicts LRU slot (B) and calls /slots/{id}?action=erase
        await foreach (var _ in adapter.StreamPureActorAsync(MakeStage("s1:C:loraC"), new ActorGenerationOptions(), CancellationToken.None)) { }
        Assert.Equal(1, adapter.EraseCount);
        Assert.Contains(handler.Requests, r => r.Path.Contains("action=erase"));

        // Preemption: start slow PreCortex, then launch Actor -> PreCortex is cancelled immediately
        var preCortexTask = adapter.InvokePreCortexRawJsonAsync(
            new PreCortexPrompt("sys", "user", "schema", "{\"type\":\"object\"}"),
            CancellationToken.None);
        await handler.PreCortexStarted.Task;

        await foreach (var _ in adapter.StreamPureActorAsync(MakeStage("s1:A:loraA"), new ActorGenerationOptions(), CancellationToken.None)) { }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preCortexTask);
        Assert.True(adapter.PreemptionCount >= 1);
        Assert.True(handler.PreCortexWasCancelled);
    }

    [Fact]
    public void AnthropicBreakpointAdapter_Places4BreakpointsOutsideTier2()
    {
        using var adapter = new AnthropicBreakpointAdapter();
        var stage = new StagePayload(
            Tier0aWorldBytes: "World Rules",
            Tier0bActorBytes: "Actor Card",
            Tier1aEpochLedgerBytes: "Epoch 1 Summary",
            Tier1bHistory:
            [
                new CanonicalMessage("user", "u1"),
                new CanonicalMessage("assistant", "a1"),
                new CanonicalMessage("user", "u2"),
                new CanonicalMessage("assistant", "a2"),
                new CanonicalMessage("user", "u3"),
                new CanonicalMessage("assistant", "a3"),
            ],
            CurrentUserPureMessage: new CanonicalMessage("user", "current input\n\n"),
            Tier2EphemeralTailStage: "<|stage_context|>\nP0 cue",
            PinSlotKey: "s1:chihiro:none",
            Mode: EngineMode.NarrativeRp);

        Assert.Equal("5m", AnthropicBreakpointAdapter.ResolveTtl(EngineMode.NarrativeRp));
        Assert.Equal("1h", AnthropicBreakpointAdapter.ResolveTtl(EngineMode.Companion));

        var dto = AnthropicBreakpointAdapter.BuildRequestDto(stage, new ActorGenerationOptions(), "claude-sonnet", stream: true, includeTier2: true);

        // BP#1 in System (Tier0), BP#2 in System (Tier1a), BP#3 in Messages at T-4 boundary, BP#4 on CurrentUserPureMessage
        int sysBreakpoints = dto.System.Count(b => b.CacheControl is not null);
        int msgBreakpoints = dto.Messages.SelectMany(m => m.Content).Count(b => b.CacheControl is not null);
        Assert.Equal(2, sysBreakpoints);
        Assert.Equal(2, msgBreakpoints);

        // Last block in last message is Tier-2 and MUST NOT have CacheControl
        var lastMsgBlocks = dto.Messages[^1].Content;
        Assert.Contains("P0 cue", lastMsgBlocks[^1].Text);
        Assert.Null(lastMsgBlocks[^1].CacheControl);
    }

    [Fact]
    public void WindowsJobObject_KillsAssignedChildProcessOnDispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var job = new WindowsJobObject("CognitiveRpTestJob");
        var psi = new ProcessStartInfo
        {
            FileName = "ping.exe",
            Arguments = "-n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };

        using var child = job.StartManagedProcess(psi);
        Assert.False(child.HasExited);

        job.Dispose();
        Assert.True(job.IsClosed);
        Assert.True(child.WaitForExit(3000), "Child process assigned to WindowsJobObject was not killed on Dispose.");
    }

    [Fact]
    public async Task ParalinguisticCueBus_ComputesDeterministicPriorAndTapsStream()
    {
        var bus = new ParalinguisticCueBus();
        float[] state = [75f, 30f, 65f, 80f, 20f, 45f];
        var prior = bus.ComputePreTurnPrior(state, ProximityBand.IntimateSubMeter, "morning_groggy");
        Assert.InRange(prior.SpeakingRateScale, 0.5f, 1.5f);
        Assert.False(string.IsNullOrWhiteSpace(prior.FreestyleTtsStyleCue));

        async IAsyncEnumerable<ActorStreamChunk> FakeStream()
        {
            yield return new ActorStreamChunk("……她低声说，", false);
            await Task.Yield();
            yield return new ActorStreamChunk("“别乱动。”", true, 50, 45, 10, "stop");
        }

        var events = new List<MultimodalStreamEvent>();
        await foreach (var ev in bus.TapActorStreamAsync(FakeStream(), prior, CancellationToken.None))
        {
            events.Add(ev);
        }

        Assert.NotEmpty(events);
        Assert.Contains(events, e => e.Kind == MultimodalCueKind.SpeechSegment);
    }
}
