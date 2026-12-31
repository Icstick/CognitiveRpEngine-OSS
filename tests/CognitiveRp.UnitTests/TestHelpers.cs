using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Memory;

namespace CognitiveRp.UnitTests;

internal sealed class MutableTestClock : IClockProvider
{
    public MutableTestClock(double initialUnixSeconds, TimeZoneInfo? timeZone = null)
    {
        CurrentWallUnixSeconds = initialUnixSeconds;
        LocalTimeZone = timeZone ?? TimeZoneInfo.CreateCustomTimeZone("TestUTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
    }

    public double CurrentWallUnixSeconds { get; set; }
    public TimeZoneInfo LocalTimeZone { get; }

    public void Advance(double seconds) => CurrentWallUnixSeconds += seconds;
}

internal sealed class TempWorkspaceDir : IDisposable
{
    public string DirPath { get; }

    public TempWorkspaceDir(string prefix = "cogrp_test")
    {
        DirPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirPath);
    }

    public string FilePath(string name) => System.IO.Path.Combine(DirPath, name);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(DirPath))
            {
                Directory.Delete(DirPath, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup in tests.
        }
    }
}

internal static class TestRepoLocator
{
    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CognitiveMaiBot.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "CognitiveRpEngine.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate CognitiveMaiBot.slnx or CognitiveRpEngine.slnx from test base directory.");
    }
}

internal static class TestDataFactory
{
    public static Half[] Embed256Array(IStaticTextEmbedder embedder, string text)
    {
        var buf = new Half[256];
        embedder.Embed256(text, buf);
        return buf;
    }

    public static ImmutableArray<Half> Embed256Immutable(IStaticTextEmbedder embedder, string text)
        => [.. Embed256Array(embedder, text)];

    public static SensoryEskRow MakeEsk(
        uint rowId,
        string key,
        uint bornNodeId,
        string ownerPov,
        ImmutableArray<string> audienceScope,
        string evidence,
        IStaticTextEmbedder? embedder = null,
        ImmutableArray<float>? encStateVec = null,
        float arousal = 0.2f,
        float valence = 0.0f,
        float unresolvedConflict = 0.1f,
        MemoryDecayTier tier = MemoryDecayTier.Episodic,
        uint? retiredAt = null,
        EpistemicMode epistemicMode = EpistemicMode.DirectWitnessed)
    {
        var semVec = embedder is not null
            ? Embed256Immutable(embedder, evidence)
            : [.. Enumerable.Repeat((Half)0f, 256)];

        return new SensoryEskRow(
            RowId: rowId,
            LogicalKey: key,
            BornNodeId: bornNodeId,
            RetiredAtNodeId: retiredAt,
            ProvenanceNodeIds: [bornNodeId],
            OwnerPov: ownerPov,
            AudienceScope: audienceScope,
            SourceTag: new SourceMonitoringTag(epistemicMode, null, 0.95f),
            TactileCues: ImmutableArray<string>.Empty,
            OlfactoryCues: ImmutableArray<string>.Empty,
            ThermalCues: ImmutableArray<string>.Empty,
            AuditorySilenceCues: ImmutableArray<string>.Empty,
            MicroSceneEvidence: evidence,
            VerbatimQuote: null,
            LinkedTotemIds: ImmutableArray<string>.Empty,
            EncStateVec: encStateVec ?? [.. new float[6]],
            StaticSemVec256: semVec,
            ArousalNorm: arousal,
            Valence: valence,
            UnresolvedConflict: unresolvedConflict,
            BaseHalfLifeSeconds: (float)StateModulationMath.GetTierBaseHalfLifeSeconds(tier),
            StcRescueBoost: 0f,
            DecayTier: tier);
    }

    public static LifecycleFactRow MakeFact(
        uint rowId,
        string key,
        uint bornNodeId,
        string ownerPov,
        ImmutableArray<string> audienceScope,
        string factText,
        IStaticTextEmbedder? embedder = null,
        LifecycleStateView stateView = LifecycleStateView.Current,
        string? supersedesKey = null,
        ImmutableArray<string>? entities = null)
    {
        var semVec = embedder is not null
            ? Embed256Immutable(embedder, factText)
            : [.. Enumerable.Repeat((Half)0f, 256)];

        return new LifecycleFactRow(
            RowId: rowId,
            LogicalKey: key,
            BornNodeId: bornNodeId,
            RetiredAtNodeId: null,
            ProvenanceNodeIds: [bornNodeId],
            OwnerPov: ownerPov,
            AudienceScope: audienceScope,
            SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 1.0f),
            FactText: factText,
            Entities: entities ?? ImmutableArray<string>.Empty,
            SupersedesKey: supersedesKey,
            ContradictsKeys: ImmutableArray<string>.Empty,
            StateView: stateView,
            SupportCount: 1,
            Confidence: 0.95f,
            StaticSemVec256: semVec);
    }
}
