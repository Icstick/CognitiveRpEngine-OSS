using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class SqliteSingleWriterTests
{
    [Fact]
    public async Task FourConcurrentWriters_ProduceZeroSqliteBusy_AndCheckpointReleasesWindowsFileLock()
    {
        using var tmp = new TempWorkspaceDir("sqlite_writer");
        var dbPath = tmp.FilePath("concurrent.db");

        await using var writer = new SqliteSingleWriterActor(dbPath);
        await writer.EnsureSchemaAsync();

        // 4 concurrent writers hammering TimelineDagStore + direct ExecuteWriteAsync batches
        var store = new TimelineDagStore(writer);
        await store.InitializeAndLoadAsync();

        var sessionIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        for (int i = 0; i < 4; i++)
        {
            await store.CreateSessionAsync(sessionIds[i], $"char_{i}", EngineMode.Companion, 1_700_000_000);
        }

        int busyExceptions = 0;
        var tasks = Enumerable.Range(0, 4).Select(workerIdx => Task.Run(async () =>
        {
            var sid = sessionIds[workerIdx];
            for (int iter = 0; iter < 25; iter++)
            {
                try
                {
                    var env = new TurnEnvelope(
                        $"env_{workerIdx}_{iter}", 0, "room", "user", ["user", "char"],
                        ImmutableDictionary<string, string>.Empty,
                        [new ChannelSpan("s", ChannelKind.PublicSpeech, $"msg {iter}", ["user", "char"], ImmutableArray<string>.Empty)],
                        1_700_000_000 + iter, 1_700_000_000 + iter);
                    await store.CommitTurnAsync(sid, EngineMode.Companion, 1_700_000_000 + iter, null, "room", env, ImmutableDictionary<string, float>.Empty);
                    await store.AppendAsync(TestDataFactory.MakeEsk(
                        0, $"esk:h:w{workerIdx}_{iter:x8}", 1, "char", ["char", "user"], $"Concurrent row {workerIdx}-{iter}"));
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 5 || ex.Message.Contains("BUSY", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref busyExceptions);
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(0, busyExceptions);

        // Flush + wal_checkpoint(TRUNCATE) + ClearPool -> immediate Windows file copy & delete must succeed
        await writer.FlushAndCheckpointAsync();
        await writer.DisposeAsync();

        var copyPath = tmp.FilePath("archived_copy.db");
        File.Copy(dbPath, copyPath, overwrite: true);
        Assert.True(File.Exists(copyPath));
        File.Delete(dbPath);
        Assert.False(File.Exists(dbPath));
    }

    [Fact]
    public async Task SpeculativePreCortexCoordinator_PromotesCompletedSandbox_AndPreemptsOnSwipe()
    {
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.NarrativeRp, 1_700_000_000);

        using var coordinator = new SpeculativePreCortexCoordinator(store);

        // Case 1: Speculative sandbox completes before user sends T+1 -> promoted with SpeculativeSandboxHit == true
        await coordinator.LaunchSpeculativeSandboxAsync(root.HeadNodeId, "draft_hash_good", _ =>
            Task.FromResult<IReadOnlyList<CognitiveRp.Kernel.Abstractions.Storage.CowRecordHeader>>(
            [
                TestDataFactory.MakeEsk(0, "esk:h:spec001", root.HeadNodeId, "chihiro", ["chihiro", "user"], "Speculatively extracted memory.")
            ]));

        var watermark = await coordinator.PromoteOrEnqueueDeferredAsync(
            parentNodeId: root.HeadNodeId,
            chosenDraftHash: "draft_hash_good",
            committedNodeId: root.HeadNodeId,
            syncFastRulesApplied: true);

        Assert.True(watermark.SyncFastRulesApplied);
        Assert.True(watermark.SpeculativeSandboxHit);
        Assert.True(watermark.AsyncPreCortexCompleted);
        Assert.Single(store.GetVisible<SensoryEskRow>(root.HeadNodeId));

        // Case 2: Slow speculative task preempted on swipe -> cancelled & deferred queue drains later
        var slowStarted = new TaskCompletionSource();
        var slowTask = coordinator.LaunchSpeculativeSandboxAsync(root.HeadNodeId, "draft_hash_slow", async ct =>
        {
            slowStarted.TrySetResult();
            await Task.Delay(5000, ct);
            return Array.Empty<CognitiveRp.Kernel.Abstractions.Storage.CowRecordHeader>();
        });
        await slowStarted.Task;

        coordinator.PreemptOnSwipeOrFastReply(root.HeadNodeId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowTask);

        var missWatermark = await coordinator.PromoteOrEnqueueDeferredAsync(
            parentNodeId: root.HeadNodeId,
            chosenDraftHash: "draft_hash_swiped_new",
            committedNodeId: root.HeadNodeId + 1,
            syncFastRulesApplied: true);
        Assert.False(missWatermark.SpeculativeSandboxHit);
        Assert.False(missWatermark.AsyncPreCortexCompleted);
        Assert.Equal(1, coordinator.PendingDeferredCount);

        int drained = await coordinator.DrainDeferredQueueAsync(idleSeconds: 10.0, (nodeId, ct) =>
            Task.FromResult<IReadOnlyList<CognitiveRp.Kernel.Abstractions.Storage.CowRecordHeader>>(
            [
                TestDataFactory.MakeEsk(0, "esk:h:deferred001", nodeId, "chihiro", ["chihiro", "user"], "Deferred backfill memory.")
            ]));
        Assert.Equal(1, drained);
        Assert.Equal(0, coordinator.PendingDeferredCount);
    }
}
