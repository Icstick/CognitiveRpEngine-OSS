using System.Collections.Immutable;
using CognitiveRp.Drivers.Theatre;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Workbench.Services;

namespace CognitiveRp.Workbench.Endpoints;

public sealed class TheatreEndpoints : IEndpointModule
{
    public string Name => "Theatre";
    public string? ClientScriptPath => "/js/theatre-studio.js";

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder api = routes.MapGroup("/api");

        api.MapGet("/dag/diff", GetDagDiff);
        api.MapGet("/theatre/epistemic-matrix/{sessionId:guid}", GetEpistemicMatrix);
        api.MapPost("/theatre/spatial", UpdateSpatialFrameAsync);
        api.MapGet("/theatre/director/{sessionId:guid}", GetDirectorState);
        api.MapPost("/theatre/director-slip", ApplyDirectorSlip);
        api.MapPost("/theatre/shatter-belief", ShatterBeliefAsync);
    }

    private static IResult GetDagDiff(
        Guid? sessionId,
        string? branchA,
        string? branchB,
        TimelineDagStore dagStore,
        WorkbenchSessionService sessions)
    {
        Guid resolvedSessionId;
        if (sessionId is { } sid && sid != Guid.Empty)
        {
            resolvedSessionId = sid;
        }
        else if (uint.TryParse(branchA, out uint parsedNodeA) && dagStore.GetNode(parsedNodeA) is { } nodeA)
        {
            resolvedSessionId = nodeA.SessionId;
        }
        else if (uint.TryParse(branchB, out uint parsedNodeB) && dagStore.GetNode(parsedNodeB) is { } nodeB)
        {
            resolvedSessionId = nodeB.SessionId;
        }
        else
        {
            return Results.BadRequest(new
            {
                error = "missing_session_id",
                message = "Query parameter 'sessionId' is required when diffing named branches."
            });
        }

        IReadOnlyList<BranchRef> branches = dagStore.ListBranches(resolvedSessionId);
        if (branches.Count == 0)
        {
            return Results.NotFound(new
            {
                error = "session_not_found",
                message = $"No branches found for session {resolvedSessionId}."
            });
        }

        BranchRef? activeBranch = dagStore.GetActiveBranchRef(resolvedSessionId);
        (string nameA, uint headA) = ResolveBranchOrNode(branchA, activeBranch ?? branches[0], branches, dagStore);

        BranchRef defaultSecond = branches.FirstOrDefault(b => !string.Equals(b.Name, nameA, StringComparison.Ordinal))
                                  ?? activeBranch
                                  ?? branches[0];
        (string nameB, uint headB) = ResolveBranchOrNode(branchB, defaultSecond, branches, dagStore);

        if (headA == 0 || headB == 0)
        {
            return Results.NotFound(new
            {
                error = "branch_not_found",
                message = $"Could not resolve branches '{branchA}' and '{branchB}'."
            });
        }

        // 1. State / Bounded Baselines diff
        ImmutableDictionary<string, float> stateA = dagStore.ReconstructStateAt(headA);
        ImmutableDictionary<string, float> stateB = dagStore.ReconstructStateAt(headB);
        var baselineDiffs = new List<NumericDiffItem>();
        foreach (string key in stateA.Keys.Union(stateB.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            float valA = stateA.GetValueOrDefault(key, 0f);
            float valB = stateB.GetValueOrDefault(key, 0f);
            if (Math.Abs(valB - valA) > 1e-4f)
            {
                baselineDiffs.Add(new NumericDiffItem(key, valA, valB, valB - valA));
            }
        }

        // 2. Character Arc Phase diff
        var arcsA = dagStore.GetVisible<CharacterArcStateRow>(headA).ToDictionary(a => $"{a.CharacterId}:{a.CounterpartId}", StringComparer.Ordinal);
        var arcsB = dagStore.GetVisible<CharacterArcStateRow>(headB).ToDictionary(a => $"{a.CharacterId}:{a.CounterpartId}", StringComparer.Ordinal);
        var arcDiffs = new List<ArcPhaseDiffItem>();
        foreach (string key in arcsA.Keys.Union(arcsB.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            arcsA.TryGetValue(key, out CharacterArcStateRow? a);
            arcsB.TryGetValue(key, out CharacterArcStateRow? b);
            if (a is null && b is not null)
            {
                arcDiffs.Add(new ArcPhaseDiffItem(b.CharacterId, b.CounterpartId, "Added", null, b.CurrentPhaseId, false, b.IsRegressedWithScar));
            }
            else if (a is not null && b is null)
            {
                arcDiffs.Add(new ArcPhaseDiffItem(a.CharacterId, a.CounterpartId, "Removed", a.CurrentPhaseId, null, a.IsRegressedWithScar, false));
            }
            else if (a is not null && b is not null &&
                     (!string.Equals(a.CurrentPhaseId, b.CurrentPhaseId, StringComparison.Ordinal) ||
                      a.IsRegressedWithScar != b.IsRegressedWithScar))
            {
                arcDiffs.Add(new ArcPhaseDiffItem(b.CharacterId, b.CounterpartId, "Changed", a.CurrentPhaseId, b.CurrentPhaseId, a.IsRegressedWithScar, b.IsRegressedWithScar));
            }
        }

        // 3. Shared Totem diff
        var totemsA = dagStore.GetVisible<SharedTotemRow>(headA).ToDictionary(t => t.TotemId, StringComparer.Ordinal);
        var totemsB = dagStore.GetVisible<SharedTotemRow>(headB).ToDictionary(t => t.TotemId, StringComparer.Ordinal);
        var totemDiffs = new List<SharedTotemDiffItem>();
        foreach (string tid in totemsA.Keys.Union(totemsB.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            totemsA.TryGetValue(tid, out SharedTotemRow? a);
            totemsB.TryGetValue(tid, out SharedTotemRow? b);
            if (a is null && b is not null)
            {
                totemDiffs.Add(new SharedTotemDiffItem(tid, b.Label, "Added", null, b.LastEvokedNodeId));
            }
            else if (a is not null && b is null)
            {
                totemDiffs.Add(new SharedTotemDiffItem(tid, a.Label, "Removed", a.LastEvokedNodeId, null));
            }
            else if (a is not null && b is not null && a.LastEvokedNodeId != b.LastEvokedNodeId)
            {
                totemDiffs.Add(new SharedTotemDiffItem(tid, b.Label, "EvokedChanged", a.LastEvokedNodeId, b.LastEvokedNodeId));
            }
        }

        // 4. Dyadic Belief flips & shatters
        var beliefsA = dagStore.GetVisible<DyadicBeliefFrameRow>(headA).ToDictionary(b => b.LogicalKey, StringComparer.Ordinal);
        var beliefsB = dagStore.GetVisible<DyadicBeliefFrameRow>(headB).ToDictionary(b => b.LogicalKey, StringComparer.Ordinal);
        var beliefDiffs = new List<DyadicBeliefDiffItem>();
        foreach (string bkey in beliefsA.Keys.Union(beliefsB.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            beliefsA.TryGetValue(bkey, out DyadicBeliefFrameRow? a);
            beliefsB.TryGetValue(bkey, out DyadicBeliefFrameRow? b);
            if (a is null && b is not null)
            {
                beliefDiffs.Add(new DyadicBeliefDiffItem(
                    bkey, b.OwnerPov, b.CounterpartId, b.PropositionSummary, "Added",
                    null, b.Stance.ToString(), null, b.ShatteredByNodeId));
            }
            else if (a is not null && b is null)
            {
                beliefDiffs.Add(new DyadicBeliefDiffItem(
                    bkey, a.OwnerPov, a.CounterpartId, a.PropositionSummary, "Removed",
                    a.Stance.ToString(), null, a.ShatteredByNodeId, null));
            }
            else if (a is not null && b is not null &&
                     (a.Stance != b.Stance ||
                      a.ShatteredByNodeId != b.ShatteredByNodeId ||
                      Math.Abs(a.Conviction - b.Conviction) > 0.05f))
            {
                string changeKind = b.ShatteredByNodeId is not null && a.ShatteredByNodeId is null
                    ? "Shattered"
                    : a.Stance != b.Stance
                        ? "StanceFlipped"
                        : "ConvictionShifted";
                beliefDiffs.Add(new DyadicBeliefDiffItem(
                    bkey, b.OwnerPov, b.CounterpartId, b.PropositionSummary, changeKind,
                    a.Stance.ToString(), b.Stance.ToString(), a.ShatteredByNodeId, b.ShatteredByNodeId));
            }
        }

        // 5. Foreshadowing Ledger diff
        var foreA = dagStore.GetVisible<ProspectiveLedgerRow>(headA)
            .Where(ForeshadowingLedger.IsForeshadowRow)
            .ToDictionary(r => r.LogicalKey, StringComparer.Ordinal);
        var foreB = dagStore.GetVisible<ProspectiveLedgerRow>(headB)
            .Where(ForeshadowingLedger.IsForeshadowRow)
            .ToDictionary(r => r.LogicalKey, StringComparer.Ordinal);
        var foreDiffs = new List<ForeshadowingDiffItem>();
        foreach (string fkey in foreA.Keys.Union(foreB.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            foreA.TryGetValue(fkey, out ProspectiveLedgerRow? a);
            foreB.TryGetValue(fkey, out ProspectiveLedgerRow? b);
            if (a is null && b is not null)
            {
                foreDiffs.Add(new ForeshadowingDiffItem(fkey, b.Scope, b.Content, "Added", null, ForeshadowingStatus.Normalize(b.Status)));
            }
            else if (a is not null && b is null)
            {
                foreDiffs.Add(new ForeshadowingDiffItem(fkey, a.Scope, a.Content, "Removed", ForeshadowingStatus.Normalize(a.Status), null));
            }
            else if (a is not null && b is not null)
            {
                string normA = ForeshadowingStatus.Normalize(a.Status);
                string normB = ForeshadowingStatus.Normalize(b.Status);
                if (!string.Equals(normA, normB, StringComparison.Ordinal))
                {
                    foreDiffs.Add(new ForeshadowingDiffItem(fkey, b.Scope, b.Content, "StatusChanged", normA, normB));
                }
            }
        }

        // 6. OffScreenClock diff
        var clocksA = dagStore.GetVisible<OffScreenClockRow>(headA).ToDictionary(c => c.ClockId, StringComparer.Ordinal);
        var clocksB = dagStore.GetVisible<OffScreenClockRow>(headB).ToDictionary(c => c.ClockId, StringComparer.Ordinal);
        var clockDiffs = new List<OffScreenClockDiffItem>();
        foreach (string cid in clocksA.Keys.Union(clocksB.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            clocksA.TryGetValue(cid, out OffScreenClockRow? a);
            clocksB.TryGetValue(cid, out OffScreenClockRow? b);
            int segA = a?.CurrentSegments ?? 0;
            int segB = b?.CurrentSegments ?? 0;
            if (a is null || b is null || segA != segB)
            {
                clockDiffs.Add(new OffScreenClockDiffItem(cid, b?.FactionOrNpcId ?? a?.FactionOrNpcId ?? "", segA, segB, b?.MaxSegments ?? a?.MaxSegments ?? 4));
            }
        }

        _ = sessions;
        return Results.Ok(new DagWorldlineDiffResponse(
            resolvedSessionId,
            nameA,
            headA,
            nameB,
            headB,
            baselineDiffs,
            arcDiffs,
            totemDiffs,
            beliefDiffs,
            foreDiffs,
            clockDiffs));
    }

    private static IResult GetEpistemicMatrix(
        Guid sessionId,
        string? branch,
        TimelineDagStore dagStore,
        WorkbenchSessionService sessions)
    {
        SessionStateResponse sessionState;
        try
        {
            sessionState = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        IReadOnlyList<BranchRef> branches = dagStore.ListBranches(sessionId);
        BranchRef targetBranch = !string.IsNullOrWhiteSpace(branch)
            ? branches.FirstOrDefault(b => string.Equals(b.Name, branch, StringComparison.Ordinal)) ?? dagStore.GetActiveBranchRef(sessionId)!
            : dagStore.GetActiveBranchRef(sessionId)!;

        uint headNodeId = targetBranch.HeadNodeId;

        IReadOnlyList<DyadicBeliefFrameRow> beliefs = dagStore.GetVisible<DyadicBeliefFrameRow>(headNodeId);
        IReadOnlyList<SensoryEskRow> esks = dagStore.GetVisible<SensoryEskRow>(headNodeId);
        IReadOnlyList<LifecycleFactRow> facts = dagStore.GetVisible<LifecycleFactRow>(headNodeId);

        var castSet = new HashSet<string>(sessionState.PresentCast, StringComparer.Ordinal);
        foreach (DyadicBeliefFrameRow b in beliefs)
        {
            if (!string.IsNullOrWhiteSpace(b.OwnerPov)) castSet.Add(b.OwnerPov);
            if (!string.IsNullOrWhiteSpace(b.CounterpartId)) castSet.Add(b.CounterpartId);
        }
        foreach (SensoryEskRow e in esks)
        {
            if (!string.IsNullOrWhiteSpace(e.OwnerPov)) castSet.Add(e.OwnerPov);
        }
        foreach (LifecycleFactRow f in facts)
        {
            if (!string.IsNullOrWhiteSpace(f.OwnerPov)) castSet.Add(f.OwnerPov);
        }

        string[] cast = [.. castSet.OrderBy(c => c, StringComparer.Ordinal)];
        var rows = new List<EpistemicSecretRowDto>();

        // 1. Group 2nd-order DyadicBeliefFrameRows by PropositionSummary
        foreach (IGrouping<string, DyadicBeliefFrameRow> group in beliefs.GroupBy(b => b.PropositionSummary, StringComparer.Ordinal))
        {
            var cells = new List<EpistemicCellDto>(cast.Length);
            foreach (string actor in cast)
            {
                DyadicBeliefFrameRow? owned = group.FirstOrDefault(g => string.Equals(g.OwnerPov, actor, StringComparison.Ordinal));
                if (owned is null)
                {
                    cells.Add(new EpistemicCellDto(actor, "Unknown", "⬛", 0f, null, false, null));
                    continue;
                }

                if (owned.ShatteredByNodeId is uint shatteredId)
                {
                    cells.Add(new EpistemicCellDto(
                        actor,
                        "DirectWitnessed",
                        "🟢",
                        owned.Conviction,
                        owned.ConcealmentMotive,
                        IsShattered: true,
                        ShatteredByNodeId: shatteredId));
                    continue;
                }

                (string status, string badge) = owned.Stance switch
                {
                    SecondOrderStance.PretendUnaware => ("PretendUnaware", "🎭"),
                    SecondOrderStance.TransparentShared => ("DirectWitnessed", "🟢"),
                    SecondOrderStance.UnilateralSecret => ("DirectWitnessed", "🟢"),
                    SecondOrderStance.SuspectedConcealment => ("InferredHypothesis", "🟣"),
                    SecondOrderStance.MisattributedBelief => ("FalseBeliefHeld", "🔴"),
                    _ => ("Unknown", "⬛")
                };

                cells.Add(new EpistemicCellDto(
                    actor,
                    status,
                    badge,
                    owned.Conviction,
                    owned.ConcealmentMotive,
                    IsShattered: false,
                    ShatteredByNodeId: null));
            }

            rows.Add(new EpistemicSecretRowDto(
                SecretId: group.First().LogicalKey,
                SecretTitle: group.Key,
                SourceKind: "DyadicBelief",
                Cells: cells));
        }

        // 2. Include asymmetric/scoped SensoryESKRows & LifecycleFactRows (secrets not globally held by all cast)
        foreach (SensoryEskRow esk in esks)
        {
            if (cast.Length > 1 && !esk.AudienceScope.IsDefault && esk.AudienceScope.Length >= cast.Length)
            {
                continue;
            }

            var cells = new List<EpistemicCellDto>(cast.Length);
            foreach (string actor in cast)
            {
                bool admitted = string.Equals(esk.OwnerPov, actor, StringComparison.Ordinal) ||
                                (!esk.AudienceScope.IsDefault && esk.AudienceScope.Contains(actor, StringComparer.Ordinal));
                if (!admitted)
                {
                    cells.Add(new EpistemicCellDto(actor, "Unknown", "⬛", 0f, null, false, null));
                    continue;
                }

                (string status, string badge) = MapEpistemicMode(esk.SourceTag.EpistemicMode);
                cells.Add(new EpistemicCellDto(actor, status, badge, esk.SourceTag.BeliefConfidence, null, false, null));
            }

            rows.Add(new EpistemicSecretRowDto(
                SecretId: esk.LogicalKey,
                SecretTitle: esk.MicroSceneEvidence,
                SourceKind: "SensoryEsk",
                Cells: cells));
        }

        foreach (LifecycleFactRow fact in facts)
        {
            if (cast.Length > 1 && !fact.AudienceScope.IsDefault && fact.AudienceScope.Length >= cast.Length)
            {
                continue;
            }

            var cells = new List<EpistemicCellDto>(cast.Length);
            foreach (string actor in cast)
            {
                bool admitted = string.Equals(fact.OwnerPov, actor, StringComparison.Ordinal) ||
                                (!fact.AudienceScope.IsDefault && fact.AudienceScope.Contains(actor, StringComparer.Ordinal));
                if (!admitted)
                {
                    cells.Add(new EpistemicCellDto(actor, "Unknown", "⬛", 0f, null, false, null));
                    continue;
                }

                (string status, string badge) = MapEpistemicMode(fact.SourceTag.EpistemicMode);
                cells.Add(new EpistemicCellDto(actor, status, badge, fact.Confidence, null, false, null));
            }

            rows.Add(new EpistemicSecretRowDto(
                SecretId: fact.LogicalKey,
                SecretTitle: fact.FactText,
                SourceKind: "LifecycleFact",
                Cells: cells));
        }

        return Results.Ok(new EpistemicMatrixResponse(
            sessionId,
            targetBranch.Name,
            headNodeId,
            cast,
            rows));
    }

    private static async Task<IResult> UpdateSpatialFrameAsync(
        UpdateSpatialRequest request,
        TimelineDagStore dagStore,
        WorkbenchSessionService sessions,
        TheatreDriver theatreDriver,
        CancellationToken ct)
    {
        try
        {
            _ = sessions.GetSessionState(request.SessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        BranchRef? branch = dagStore.GetActiveBranchRef(request.SessionId);
        if (branch is null)
        {
            return Results.NotFound(new { error = "branch_not_found", message = "Active branch not found." });
        }

        uint headNodeId = branch.HeadNodeId;
        IReadOnlyList<SceneSpatialFrameRow> existingFrames = dagStore.GetVisible<SceneSpatialFrameRow>(headNodeId);
        SceneSpatialFrameRow? prev = existingFrames.Count > 0 ? existingFrames[^1] : null;

        string enclosure = !string.IsNullOrWhiteSpace(request.SceneEnclosureConstraint)
            ? request.SceneEnclosureConstraint.Trim()
            : prev?.SceneEnclosureConstraint ?? "室内对峙空间";

        ImmutableArray<ActorEmbodimentState> castBodies = request.CastBodies is not null
            ? [.. request.CastBodies.Select(b => new ActorEmbodimentState(
                b.ActorId,
                string.IsNullOrWhiteSpace(b.SubZoneId) ? "center" : b.SubZoneId,
                b.Posture,
                string.IsNullOrWhiteSpace(b.HeldLeft) ? null : b.HeldLeft,
                string.IsNullOrWhiteSpace(b.HeldRight) ? null : b.HeldRight,
                string.IsNullOrWhiteSpace(b.PhysicalConditionTag) ? null : b.PhysicalConditionTag))]
            : prev?.CastBodies ?? ImmutableArray<ActorEmbodimentState>.Empty;

        ImmutableDictionary<string, ProximityBand> proximity = prev?.PairwiseProximity
                                                               ?? ImmutableDictionary<string, ProximityBand>.Empty;
        if (request.PairwiseProximity is not null)
        {
            var builder = proximity.ToBuilder();
            foreach ((string k, ProximityBand band) in request.PairwiseProximity)
            {
                builder[k] = band;
            }
            proximity = builder.ToImmutable();
        }

        ImmutableArray<FocalPropState> props = request.FocalProps is not null
            ? [.. request.FocalProps.Select(p => new FocalPropState(
                p.PropId,
                p.Label,
                p.HolderOrZone,
                p.PhysicalState,
                p.DecayAfterSceneSeconds,
                p.DecayedPhysicalState))]
            : prev?.FocalProps ?? ImmutableArray<FocalPropState>.Empty;

        string logicalKey = prev?.LogicalKey ?? $"scene_spatial:h:{request.SessionId:N}"[..32];
        if (prev is not null)
        {
            await dagStore.RetireAsync(prev.LogicalKey, headNodeId, ct).ConfigureAwait(false);
        }

        ImmutableArray<uint> provenance = prev is null || prev.ProvenanceNodeIds.IsDefault
            ? [headNodeId]
            : prev.ProvenanceNodeIds.Contains(headNodeId)
                ? prev.ProvenanceNodeIds
                : prev.ProvenanceNodeIds.Add(headNodeId);

        var nextFrame = new SceneSpatialFrameRow(
            RowId: 0,
            LogicalKey: logicalKey,
            BornNodeId: headNodeId,
            RetiredAtNodeId: null,
            ProvenanceNodeIds: provenance,
            SceneEnclosureConstraint: enclosure,
            CastBodies: castBodies,
            PairwiseProximity: proximity,
            FocalProps: props);

        uint assignedId = await dagStore.AppendAsync(nextFrame, ct).ConfigureAwait(false);
        SceneSpatialFrameRow saved = nextFrame with { RowId = assignedId };

        IReadOnlyList<DyadicBeliefFrameRow> beliefs = dagStore.GetVisible<DyadicBeliefFrameRow>(headNodeId);
        TheatreBranchState branchState = theatreDriver.GetBranchState(headNodeId);
        EpistemicSpatialEvaluation eval = theatreDriver.EpistemicSpatial.Evaluate(
            headNodeId,
            viewerActorId: castBodies.FirstOrDefault().ActorId ?? string.Empty,
            primarySpeakerId: castBodies.FirstOrDefault().ActorId ?? string.Empty,
            currentSceneTs: branchState.Clock.SceneTs,
            frameBornSceneTs: branchState.Clock.SceneTs,
            beliefFrames: beliefs,
            spatialFrame: saved);

        return Results.Ok(new
        {
            spatialFrame = saved,
            spatialMicroAnchor = eval.SpatialMicroAnchor,
            hasPropDecayOccurred = eval.HasPropDecayOccurred
        });
    }

    private static IResult GetDirectorState(
        Guid sessionId,
        TimelineDagStore dagStore,
        ICepackAssetStore assetStore,
        WorkbenchSessionService sessions,
        TheatreDriver theatreDriver)
    {
        SessionStateResponse sessionState;
        try
        {
            sessionState = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        uint headNodeId = sessionState.HeadNodeId;
        TheatreBranchState branchState = theatreDriver.GetBranchState(headNodeId);

        IReadOnlyList<OffScreenClockRow> clocks = dagStore.GetVisible<OffScreenClockRow>(headNodeId);
        IReadOnlyList<ProspectiveLedgerRow> ledgerRows = dagStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        IReadOnlyList<StoryletReadinessRow> readinessRows = dagStore.GetVisible<StoryletReadinessRow>(headNodeId);
        IReadOnlyList<SceneSpatialFrameRow> spatialRows = dagStore.GetVisible<SceneSpatialFrameRow>(headNodeId);
        SceneSpatialFrameRow? spatialFrame = spatialRows.Count > 0 ? spatialRows[^1] : null;

        CepackDriverCatalog? catalog = assetStore.GetCatalog(sessionState.CharacterId);
        IReadOnlyList<StoryletSpec> storylets = catalog is not null && !catalog.Storylets.IsDefault
            ? catalog.Storylets
            : Array.Empty<StoryletSpec>();

        // Evaluate current hot-path directive without mutating state
        var ctx = new TurnContext(
            HeadNodeId: headNodeId,
            Mode: EngineMode.NarrativeRp,
            ChannelScope: ChannelScope.SceneEnsemble,
            PresentCast: [.. sessionState.PresentCast],
            WallTs: 0.0,
            SceneTs: branchState.Clock.SceneTs,
            SceneTurn: branchState.Clock.SceneTurn,
            ViewerActorId: sessionState.CharacterId,
            UserInputText: string.Empty,
            CharacterId: sessionState.CharacterId);

        var signals = new TurnSignals(
            IsOwner: true,
            MentionsBot: true,
            MentionsOther: false,
            IsMediaOnly: false,
            PendingGroupMessages: 0,
            RecentSelfMessageRatio: 0.2,
            HasSevereDeviation: false,
            LastBotSendTs: 0.0,
            LastUserMsgTs: 0.0,
            CurrentState6D: sessionState.State6D.ToImmutableDictionary(StringComparer.Ordinal),
            ActiveCircadianFlags: ImmutableArray<string>.Empty);

        StageDirective directive = theatreDriver.HotPathDirect(in ctx, in signals);

        OffScreenClockStepResult clockStep = OffScreenClockEngine.EvaluateStep(clocks, branchState.Clock.SceneTs);
        ForeshadowingAuditResult foreshadowAudit = theatreDriver.Foreshadowing.Audit(
            ledgerRows,
            branchState.Clock.SceneTurn,
            branchState.ChapterPayoffs);

        var readinessMap = readinessRows.ToDictionary(r => r.StoryletId, r => r.NlReadyScore, StringComparer.Ordinal);
        var storyletDtos = storylets.Select(s => new StoryletSummaryDto(
            s.StoryletId,
            s.Scope,
            s.ActorWant,
            s.ActiveFriction,
            s.CommitmentAnchor,
            s.HookType,
            s.MoodMotif,
            s.TensionDelta,
            s.Irreversible,
            readinessMap.TryGetValue(s.StoryletId, out float nlScore) ? nlScore : null,
            string.Equals(s.StoryletId, directive.SelectedBeatId, StringComparison.Ordinal))).ToArray();

        var clockDtos = clocks.Select(c =>
        {
            int maxSeg = OffScreenClockEngine.NormalizeMaxSegments(c.MaxSegments);
            return new OffScreenClockDto(
                c.ClockId,
                c.FactionOrNpcId,
                c.CurrentSegments,
                maxSeg,
                Math.Round(c.CurrentSegments / (double)maxSeg, 3),
                c.ConsequenceStoryletId,
                c.CurrentSegments * 2 >= maxSeg,
                c.CurrentSegments >= maxSeg,
                c.RumorTraceCues);
        }).ToArray();

        var foreshadowDtos = ledgerRows
            .Where(ForeshadowingLedger.IsForeshadowRow)
            .Select(f => new ForeshadowingItemDto(
                f.LogicalKey,
                f.Scope,
                f.Content,
                ForeshadowingStatus.Normalize(f.Status),
                f.ExpectedPayoffBeat,
                f.LastHintedBeat,
                f.AnchorTags))
            .ToArray();

        return Results.Ok(new TheatreDirectorResponse(
            sessionId,
            headNodeId,
            branchState.Clock,
            branchState.CurrentTension,
            branchState.TargetTension,
            branchState.FlatBeats,
            branchState.ChapterPayoffs,
            directive.SelectedBeatId,
            directive.ActiveCommitmentAnchor,
            directive.EphemeralP0Cue,
            directive.BeatAborted,
            directive.SelectedActors,
            directive.UseStaggeredDualBurst,
            storyletDtos,
            clockDtos,
            clockStep.LeakedRumorCues,
            clockStep.UnlockedStoryletIds,
            foreshadowDtos,
            foreshadowAudit.OverdueCount,
            foreshadowAudit.NonUrgentPayoffBlocked,
            spatialFrame));
    }

    private static IResult ApplyDirectorSlip(
        DirectorSlipRequest request,
        WorkbenchSessionService sessions)
    {
        try
        {
            TurnPreviewResponse preview = sessions.PreviewTurn(new TurnPreviewRequest(
                SessionId: request.SessionId,
                QueryText: request.QueryText,
                ViewerActorId: request.ViewerActorId,
                Overrides: new UserOverridesDto(
                    PinnedKeys: request.PinnedKeys,
                    MutedKeys: request.MutedKeys,
                    SwappedBeatId: request.SwappedBeatId,
                    DirectorSlip: request.DirectorSlip,
                    TensionOverride: request.TensionOverride),
                ChannelScope: ChannelScope.SceneEnsemble));

            return Results.Ok(preview);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }
    }

    private static async Task<IResult> ShatterBeliefAsync(
        ShatterBeliefRequest request,
        TimelineDagStore dagStore,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(request.SessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        uint headNodeId = sess.HeadNodeId;
        IReadOnlyList<DyadicBeliefFrameRow> beliefs = dagStore.GetVisible<DyadicBeliefFrameRow>(headNodeId);
        DyadicBeliefFrameRow? match = beliefs.FirstOrDefault(b =>
            string.Equals(b.LogicalKey, request.LogicalKey, StringComparison.Ordinal));
        if (match is null)
        {
            return Results.NotFound(new { error = "belief_not_found", message = $"Visible belief '{request.LogicalKey}' not found at node #{headNodeId}." });
        }

        await dagStore.RetireAsync(match.LogicalKey, headNodeId, ct).ConfigureAwait(false);
        ImmutableArray<uint> provenance = match.ProvenanceNodeIds.IsDefault
            ? [headNodeId]
            : match.ProvenanceNodeIds.Contains(headNodeId)
                ? match.ProvenanceNodeIds
                : match.ProvenanceNodeIds.Add(headNodeId);

        var updated = match with
        {
            RowId = 0,
            BornNodeId = headNodeId,
            RetiredAtNodeId = null,
            ProvenanceNodeIds = provenance,
            Stance = SecondOrderStance.TransparentShared,
            ShatteredByNodeId = headNodeId,
            ReappraisedMeaning = string.IsNullOrWhiteSpace(request.ReappraisedMeaning)
                ? match.ReappraisedMeaning
                : request.ReappraisedMeaning.Trim()
        };

        uint assignedId = await dagStore.AppendAsync(updated, ct).ConfigureAwait(false);
        return Results.Ok(updated with { RowId = assignedId });
    }

    private static (string Name, uint HeadNodeId) ResolveBranchOrNode(
        string? nameOrNode,
        BranchRef fallback,
        IReadOnlyList<BranchRef> branches,
        TimelineDagStore dagStore)
    {
        if (string.IsNullOrWhiteSpace(nameOrNode))
        {
            return (fallback.Name, fallback.HeadNodeId);
        }

        BranchRef? byName = branches.FirstOrDefault(b => string.Equals(b.Name, nameOrNode.Trim(), StringComparison.Ordinal));
        if (byName is not null)
        {
            return (byName.Name, byName.HeadNodeId);
        }

        if (uint.TryParse(nameOrNode.Trim(), out uint nodeId) && dagStore.GetNode(nodeId) is not null)
        {
            return ($"node#{nodeId}", nodeId);
        }

        return (nameOrNode.Trim(), 0);
    }

    private static (string Status, string Badge) MapEpistemicMode(EpistemicMode mode) => mode switch
    {
        EpistemicMode.DirectWitnessed => ("DirectWitnessed", "🟢"),
        EpistemicMode.OverheardPartial => ("ToldByOther", "🟡"),
        EpistemicMode.ToldByOther => ("ToldByOther", "🟡"),
        EpistemicMode.InferredHypothesis => ("InferredHypothesis", "🟣"),
        EpistemicMode.FalseBeliefHeld => ("FalseBeliefHeld", "🔴"),
        _ => ("Unknown", "⬛")
    };

    // DTOs for Theatre Workbench Endpoints
    public sealed record NumericDiffItem(string Key, float ValueA, float ValueB, float Delta);
    public sealed record ArcPhaseDiffItem(string CharacterId, string CounterpartId, string ChangeKind, string? PhaseA, string? PhaseB, bool RegressedA, bool RegressedB);
    public sealed record SharedTotemDiffItem(string TotemId, string Label, string ChangeKind, uint? EvokedNodeA, uint? EvokedNodeB);
    public sealed record DyadicBeliefDiffItem(string LogicalKey, string OwnerPov, string CounterpartId, string Proposition, string ChangeKind, string? StanceA, string? StanceB, uint? ShatteredA, uint? ShatteredB);
    public sealed record ForeshadowingDiffItem(string LogicalKey, string Scope, string Content, string ChangeKind, string? StatusA, string? StatusB);
    public sealed record OffScreenClockDiffItem(string ClockId, string FactionOrNpcId, int SegmentsA, int SegmentsB, int MaxSegments);

    public sealed record DagWorldlineDiffResponse(
        Guid SessionId,
        string BranchA,
        uint HeadNodeA,
        string BranchB,
        uint HeadNodeB,
        IReadOnlyList<NumericDiffItem> BaselineDeltas,
        IReadOnlyList<ArcPhaseDiffItem> ArcPhaseDiffs,
        IReadOnlyList<SharedTotemDiffItem> SharedTotemDiffs,
        IReadOnlyList<DyadicBeliefDiffItem> DyadicBeliefDiffs,
        IReadOnlyList<ForeshadowingDiffItem> ForeshadowingDiffs,
        IReadOnlyList<OffScreenClockDiffItem> OffScreenClockDiffs);

    public sealed record EpistemicCellDto(
        string ActorId,
        string Status,
        string Badge,
        float Conviction,
        string? ConcealmentMotive,
        bool IsShattered,
        uint? ShatteredByNodeId);

    public sealed record EpistemicSecretRowDto(
        string SecretId,
        string SecretTitle,
        string SourceKind,
        IReadOnlyList<EpistemicCellDto> Cells);

    public sealed record EpistemicMatrixResponse(
        Guid SessionId,
        string BranchName,
        uint HeadNodeId,
        IReadOnlyList<string> Cast,
        IReadOnlyList<EpistemicSecretRowDto> Secrets);

    public sealed record ActorEmbodimentUpdateDto(
        string ActorId,
        string? SubZoneId,
        PostureKind Posture,
        string? HeldLeft = null,
        string? HeldRight = null,
        string? PhysicalConditionTag = null);

    public sealed record FocalPropUpdateDto(
        string PropId,
        string Label,
        string HolderOrZone,
        string PhysicalState,
        double? DecayAfterSceneSeconds = null,
        string? DecayedPhysicalState = null);

    public sealed record UpdateSpatialRequest(
        Guid SessionId,
        string? SceneEnclosureConstraint = null,
        IReadOnlyList<ActorEmbodimentUpdateDto>? CastBodies = null,
        IReadOnlyDictionary<string, ProximityBand>? PairwiseProximity = null,
        IReadOnlyList<FocalPropUpdateDto>? FocalProps = null);

    public sealed record StoryletSummaryDto(
        string StoryletId,
        string Scope,
        string ActorWant,
        string ActiveFriction,
        string CommitmentAnchor,
        string HookType,
        string MoodMotif,
        float TensionDelta,
        bool Irreversible,
        float? NlReadyScore,
        bool IsSelected);

    public sealed record OffScreenClockDto(
        string ClockId,
        string FactionOrNpcId,
        int CurrentSegments,
        int MaxSegments,
        double ProgressRatio,
        string ConsequenceStoryletId,
        bool RumorThresholdReached,
        bool ConsequenceUnlocked,
        ImmutableArray<string> RumorTraceCues);

    public sealed record ForeshadowingItemDto(
        string LogicalKey,
        string Scope,
        string Content,
        string Status,
        int ExpectedPayoffBeat,
        int LastHintedBeat,
        ImmutableArray<string> AnchorTags);

    public sealed record TheatreDirectorResponse(
        Guid SessionId,
        uint HeadNodeId,
        SceneClockState SceneClock,
        float CurrentTension,
        float TargetTension,
        int FlatBeats,
        int ChapterPayoffs,
        string? SelectedBeatId,
        string? ActiveCommitmentAnchor,
        string EphemeralP0Cue,
        bool BeatAborted,
        ImmutableArray<string> SelectedActors,
        bool UseStaggeredDualBurst,
        IReadOnlyList<StoryletSummaryDto> Storylets,
        IReadOnlyList<OffScreenClockDto> OffScreenClocks,
        ImmutableArray<string> LeakedRumorCues,
        ImmutableArray<string> UnlockedStoryletIds,
        IReadOnlyList<ForeshadowingItemDto> ForeshadowingItems,
        int OverdueForeshadowCount,
        bool NonUrgentPayoffBlocked,
        SceneSpatialFrameRow? SpatialFrame);

    public sealed record DirectorSlipRequest(
        Guid SessionId,
        string? QueryText = null,
        string? ViewerActorId = null,
        IReadOnlyList<string>? PinnedKeys = null,
        IReadOnlyList<string>? MutedKeys = null,
        string? SwappedBeatId = null,
        string? DirectorSlip = null,
        float? TensionOverride = null);

    public sealed record ShatterBeliefRequest(
        Guid SessionId,
        string LogicalKey,
        string? ReappraisedMeaning = null);
}
