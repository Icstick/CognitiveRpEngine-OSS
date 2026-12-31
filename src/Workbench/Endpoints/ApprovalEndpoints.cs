using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.SleepDirector;
using CognitiveRp.SleepDirector.Dpo;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;

namespace CognitiveRp.Workbench.Endpoints;

public sealed record ApprovalDecideRequest(
    Guid? SessionId,
    string Decision,
    string? Reason = null);

public sealed record SleepRunTriggerRequest(
    int? MaxTokensPerRun = null,
    int? MaxNodesPerBatch = null,
    bool? RunDpoRedaction = null,
    bool? PersistProposals = null,
    bool? BetrayalTriggered = null);

public sealed record PendingApprovalItemDto(
    string Id,
    uint RowId,
    string LogicalKey,
    string ItemKind,
    string SubKind,
    string Scope,
    string Title,
    string Detail,
    string Approval,
    uint BornNodeId,
    ImmutableArray<string> Tags);

public sealed class ApprovalEndpoints : IEndpointModule
{
    private readonly SleepOrchestrator _sleepOrchestrator;

    public ApprovalEndpoints(ITokenCounter? tokenCounter = null)
    {
        _sleepOrchestrator = new SleepOrchestrator(tokenCounter: tokenCounter);
    }

    public string Name => "Approval";
    public string? ClientScriptPath => "/js/approval-desk.js";

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder api = routes.MapGroup("/api");

        api.MapGet("/approval/pending/{sessionId:guid}", GetPendingApprovals);
        api.MapPost("/approval/{id}/decide", DecideApprovalAsync);
        api.MapPost("/sleep/run/{sessionId:guid}", RunSleepCycleAsync);
        api.MapPost("/sleep/{sessionId:guid}/run", RunSleepCycleAsync);
    }

    private static IResult GetPendingApprovals(
        Guid sessionId,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        uint headNodeId = sess.HeadNodeId;
        var items = CollectPendingItems(cowStore, headNodeId);

        return Results.Ok(new
        {
            sessionId,
            headNodeId,
            count = items.Count,
            items
        });
    }

    private static async Task<IResult> DecideApprovalAsync(
        string id,
        ApprovalDecideRequest request,
        WorkbenchSessionService sessions,
        TimelineDagStore dagStore,
        ICowRecordStore cowStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Results.BadRequest(new { error = "invalid_id", message = "Approval item id is required." });
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Decision))
        {
            return Results.BadRequest(new { error = "invalid_decision", message = "Decision ('approve' | 'reject' | 'revoke') is required." });
        }

        ApprovalStatus? targetApproval = ParseDecision(request.Decision);
        if (targetApproval is null)
        {
            return Results.BadRequest(new
            {
                error = "unsupported_decision",
                message = $"Unsupported decision '{request.Decision}'. Expected 'approve', 'reject', or 'revoke'."
            });
        }

        if (request.SessionId is null || request.SessionId == Guid.Empty)
        {
            return Results.BadRequest(new { error = "missing_session_id", message = "sessionId is required." });
        }

        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(request.SessionId.Value);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        uint headNodeId = sess.HeadNodeId;
        string normalizedId = Uri.UnescapeDataString(id).Trim();
        bool hasNumericId = uint.TryParse(normalizedId, out uint numericRowId);
        double now = clock.CurrentWallUnixSeconds;
        string? cleanReason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();

        // 1. Search ProspectiveLedgerRow (taboo / air_lesson / promise / nudge / etc.)
        var ledgerRows = cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        ProspectiveLedgerRow? ledgerMatch = ledgerRows.FirstOrDefault(r =>
            (hasNumericId && r.RowId == numericRowId) ||
            string.Equals(r.LogicalKey, normalizedId, StringComparison.Ordinal));

        if (ledgerMatch is not null)
        {
            await cowStore.RetireAsync(ledgerMatch.LogicalKey, headNodeId, ct).ConfigureAwait(false);

            ImmutableArray<string> nextTags = ledgerMatch.AnchorTags.IsDefault
                ? ImmutableArray<string>.Empty
                : ledgerMatch.AnchorTags;
            if (cleanReason is not null)
            {
                nextTags = nextTags.Add($"decision_reason:{cleanReason}");
            }

            var updatedLedger = ledgerMatch with
            {
                RowId = 0,
                BornNodeId = headNodeId,
                RetiredAtNodeId = targetApproval.Value is ApprovalStatus.Rejected or ApprovalStatus.Revoked ? headNodeId : null,
                Status = MapLedgerStatusString(targetApproval.Value),
                Approval = targetApproval.Value,
                LastRemindedAtTs = targetApproval.Value == ApprovalStatus.Approved ? now : ledgerMatch.LastRemindedAtTs,
                AnchorTags = nextTags,
                ProvenanceNodeIds = AppendProvenance(ledgerMatch.ProvenanceNodeIds, headNodeId)
            };

            uint assignedId = await cowStore.AppendAsync(updatedLedger, ct).ConfigureAwait(false);
            updatedLedger = updatedLedger with { RowId = assignedId };

            // Enforce FIFO cap when approving air_lesson (group=4, private=2)
            if (targetApproval == ApprovalStatus.Approved &&
                string.Equals(updatedLedger.EntryKind, "air_lesson", StringComparison.Ordinal))
            {
                await EnforceAirLessonFifoCapAsync(cowStore, headNodeId, updatedLedger, ct).ConfigureAwait(false);
            }

            return Results.Ok(new
            {
                sessionId = sess.SessionId,
                headNodeId,
                itemKind = nameof(ProspectiveLedgerRow),
                logicalKey = updatedLedger.LogicalKey,
                rowId = updatedLedger.RowId,
                previousApproval = ledgerMatch.Approval.ToString(),
                approval = updatedLedger.Approval.ToString(),
                reason = cleanReason
            });
        }

        // 2. Search IfThenScriptRow
        var scriptRows = cowStore.GetVisible<IfThenScriptRow>(headNodeId);
        IfThenScriptRow? scriptMatch = scriptRows.FirstOrDefault(r =>
            (hasNumericId && r.RowId == numericRowId) ||
            string.Equals(r.LogicalKey, normalizedId, StringComparison.Ordinal));

        if (scriptMatch is not null)
        {
            await cowStore.RetireAsync(scriptMatch.LogicalKey, headNodeId, ct).ConfigureAwait(false);

            ScriptLifecycle nextLifecycle = targetApproval.Value switch
            {
                ApprovalStatus.Approved => ScriptLifecycle.Promoted,
                ApprovalStatus.Rejected => ScriptLifecycle.Rejected,
                ApprovalStatus.Revoked => ScriptLifecycle.Decayed,
                _ => scriptMatch.Lifecycle
            };

            var updatedScript = scriptMatch with
            {
                RowId = 0,
                BornNodeId = headNodeId,
                RetiredAtNodeId = targetApproval.Value is ApprovalStatus.Rejected or ApprovalStatus.Revoked ? headNodeId : null,
                Lifecycle = nextLifecycle,
                Approval = targetApproval.Value,
                ProvenanceNodeIds = AppendProvenance(scriptMatch.ProvenanceNodeIds, headNodeId)
            };

            uint assignedId = await cowStore.AppendAsync(updatedScript, ct).ConfigureAwait(false);
            updatedScript = updatedScript with { RowId = assignedId };

            return Results.Ok(new
            {
                sessionId = sess.SessionId,
                headNodeId,
                itemKind = nameof(IfThenScriptRow),
                logicalKey = updatedScript.LogicalKey,
                rowId = updatedScript.RowId,
                previousApproval = scriptMatch.Approval.ToString(),
                approval = updatedScript.Approval.ToString(),
                lifecycle = updatedScript.Lifecycle.ToString(),
                reason = cleanReason
            });
        }

        // 3. Search CharacterArcStateRow
        var arcRows = cowStore.GetVisible<CharacterArcStateRow>(headNodeId);
        CharacterArcStateRow? arcMatch = arcRows.FirstOrDefault(r =>
            (hasNumericId && r.RowId == numericRowId) ||
            string.Equals(r.LogicalKey, normalizedId, StringComparison.Ordinal));

        if (arcMatch is not null)
        {
            await cowStore.RetireAsync(arcMatch.LogicalKey, headNodeId, ct).ConfigureAwait(false);

            var updatedArc = arcMatch with
            {
                RowId = 0,
                BornNodeId = headNodeId,
                RetiredAtNodeId = targetApproval.Value is ApprovalStatus.Rejected or ApprovalStatus.Revoked ? headNodeId : null,
                Approval = targetApproval.Value,
                ProvenanceNodeIds = AppendProvenance(arcMatch.ProvenanceNodeIds, headNodeId)
            };

            uint assignedId = await cowStore.AppendAsync(updatedArc, ct).ConfigureAwait(false);
            updatedArc = updatedArc with { RowId = assignedId };

            return Results.Ok(new
            {
                sessionId = sess.SessionId,
                headNodeId,
                itemKind = nameof(CharacterArcStateRow),
                logicalKey = updatedArc.LogicalKey,
                rowId = updatedArc.RowId,
                previousApproval = arcMatch.Approval.ToString(),
                approval = updatedArc.Approval.ToString(),
                phaseId = updatedArc.CurrentPhaseId,
                reason = cleanReason
            });
        }

        _ = dagStore;
        return Results.NotFound(new { error = "approval_item_not_found", message = $"No visible approval item '{id}' found on head node #{headNodeId}." });
    }

    private async Task<IResult> RunSleepCycleAsync(
        Guid sessionId,
        HttpContext context,
        WorkbenchSessionService sessions,
        ITimelineReadStore timelineStore,
        ICowRecordStore cowStore,
        ICepackAssetStore cepackStore,
        IClockProvider clock,
        SqliteSingleWriterActor db,
        IModelGateway gateway,
        WorkbenchOptions workbenchOptions,
        CancellationToken ct)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        SleepRunTriggerRequest? body = null;
        if (context.Request.ContentLength is > 0)
        {
            try
            {
                body = await context.Request.ReadFromJsonAsync<SleepRunTriggerRequest>(ct).ConfigureAwait(false);
            }
            catch
            {
                return Results.BadRequest(new { error = "invalid_json", message = "Invalid sleep run request JSON." });
            }
        }

        double sleepWallTs = clock.CurrentWallUnixSeconds;
        var runReq = new SleepRunRequest(
            SessionId: sessionId,
            CharacterId: sess.CharacterId,
            HeadNodeId: sess.HeadNodeId,
            SleepNodeId: sess.HeadNodeId,
            SleepWallTs: sleepWallTs,
            CounterpartId: "user",
            ActivePovActorId: sess.CharacterId,
            BetrayalTriggered: body?.BetrayalTriggered ?? false);

        var runOpts = new SleepRunOptions(
            MaxTokensPerRun: Math.Clamp(body?.MaxTokensPerRun ?? 16_000, 256, 128_000),
            MaxNodesPerBatch: Math.Clamp(body?.MaxNodesPerBatch ?? 64, 1, 512),
            PersistProposals: body?.PersistProposals ?? true,
            RunDpoRedaction: body?.RunDpoRedaction ?? false,
            DpoOptions: new DpoRedactionOptions(KeyFilePath: workbenchOptions.DpoKeyPath));

        SleepRunResult result = await _sleepOrchestrator.RunSleepCycleAsync(
            cowStore,
            timelineStore,
            cepackStore,
            runReq,
            runOpts,
            db,
            gateway,
            ct).ConfigureAwait(false);

        var pendingAfter = CollectPendingItems(cowStore, sess.HeadNodeId);

        return Results.Ok(new
        {
            sessionId,
            characterId = sess.CharacterId,
            headNodeId = sess.HeadNodeId,
            nodesProcessed = result.NodesProcessed,
            tokensConsumed = result.TokensConsumed,
            budgetExhausted = result.BudgetExhausted,
            lintedCount = result.LintedTurns.Count,
            taintedCount = result.TaintedNodeIds.Count,
            taintedNodeIds = result.TaintedNodeIds.OrderBy(x => x).ToArray(),
            persistedProposalsCount = result.PersistedProposals.Count,
            nrem = result.NremResult is null
                ? null
                : new
                {
                    partitionsProcessed = result.NremResult.PartitionsProcessed,
                    rowsEvaluated = result.NremResult.RowsEvaluated,
                    edgesCreated = result.NremResult.CreatedEdges.Count,
                    archivedCount = result.NremResult.ArchivedRecords.Count
                },
            rem = result.RemResult is null
                ? null
                : new
                {
                    partitionsScanned = result.RemResult.PartitionsScanned,
                    nodesVisited = result.RemResult.NodesVisited,
                    tokensConsumed = result.RemResult.TokensConsumed,
                    draftsCount = result.RemResult.Drafts.Count
                },
            arc = result.ArcResult is null
                ? null
                : new
                {
                    transitionProposed = result.ArcResult.TransitionProposed,
                    regressionTriggered = result.ArcResult.RegressionTriggered,
                    proposedPhaseId = result.ArcResult.ProposedRow?.CurrentPhaseId,
                    diagnosticReason = result.ArcResult.DiagnosticReason
                },
            dpo = result.DpoResult is null
                ? null
                : new
                {
                    totalEvaluated = result.DpoResult.TotalEvaluated,
                    exportedCount = result.DpoResult.ExportedCount,
                    rejectedCount = result.DpoResult.RejectedCount,
                    outputJsonlPath = result.DpoResult.OutputJsonlPath
                },
            pendingCount = pendingAfter.Count
        });
    }

    private static List<PendingApprovalItemDto> CollectPendingItems(ICowRecordStore cowStore, uint headNodeId)
    {
        var items = new List<PendingApprovalItemDto>();

        foreach (ProspectiveLedgerRow row in cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId))
        {
            if (row.Approval != ApprovalStatus.PendingApproval)
            {
                continue;
            }

            string subKind = string.IsNullOrWhiteSpace(row.EntryKind) ? "ledger" : row.EntryKind;
            items.Add(new PendingApprovalItemDto(
                Id: row.LogicalKey,
                RowId: row.RowId,
                LogicalKey: row.LogicalKey,
                ItemKind: "ProspectiveLedgerRow",
                SubKind: subKind,
                Scope: row.Scope,
                Title: $"[{subKind}] {row.Content}",
                Detail: $"scope={row.Scope} · status={row.Status}",
                Approval: row.Approval.ToString(),
                BornNodeId: row.BornNodeId,
                Tags: row.AnchorTags));
        }

        foreach (IfThenScriptRow script in cowStore.GetVisible<IfThenScriptRow>(headNodeId))
        {
            if (script.Approval != ApprovalStatus.PendingApproval)
            {
                continue;
            }

            items.Add(new PendingApprovalItemDto(
                Id: script.LogicalKey,
                RowId: script.RowId,
                LogicalKey: script.LogicalKey,
                ItemKind: "IfThenScriptRow",
                SubKind: "if_then",
                Scope: script.OwnerPov,
                Title: $"若「{script.IfObservableCue}」→「{script.ThenExpectedState}」",
                Detail: $"target={script.TargetId} · bias={script.MicroResponseBias}",
                Approval: script.Approval.ToString(),
                BornNodeId: script.BornNodeId,
                Tags: ImmutableArray<string>.Empty));
        }

        foreach (CharacterArcStateRow arc in cowStore.GetVisible<CharacterArcStateRow>(headNodeId))
        {
            if (arc.Approval != ApprovalStatus.PendingApproval)
            {
                continue;
            }

            items.Add(new PendingApprovalItemDto(
                Id: arc.LogicalKey,
                RowId: arc.RowId,
                LogicalKey: arc.LogicalKey,
                ItemKind: "CharacterArcStateRow",
                SubKind: "arc_phase",
                Scope: $"{arc.CharacterId}:{arc.CounterpartId}",
                Title: $"Arc → {arc.CurrentPhaseId}{(arc.IsRegressedWithScar ? " (Scar)" : string.Empty)}",
                Detail: $"crucibleNodes={arc.QualifyingCrucibleNodes.Length} · regressed={arc.IsRegressedWithScar}",
                Approval: arc.Approval.ToString(),
                BornNodeId: arc.BornNodeId,
                Tags: ImmutableArray<string>.Empty));
        }

        return items;
    }

    private static ApprovalStatus? ParseDecision(string decision) => decision.Trim().ToLowerInvariant() switch
    {
        "approve" or "approved" => ApprovalStatus.Approved,
        "reject" or "rejected" => ApprovalStatus.Rejected,
        "revoke" or "revoked" => ApprovalStatus.Revoked,
        _ => null
    };

    private static string MapLedgerStatusString(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Approved => "approved",
        ApprovalStatus.Rejected => "rejected",
        ApprovalStatus.Revoked => "revoked",
        _ => "pending_approval"
    };

    private static async Task EnforceAirLessonFifoCapAsync(
        ICowRecordStore cowStore,
        uint headNodeId,
        ProspectiveLedgerRow approved,
        CancellationToken ct)
    {
        string targetScope = string.Equals(approved.Scope, "private", StringComparison.OrdinalIgnoreCase)
            ? "private"
            : "group";
        int cap = targetScope == "private" ? 2 : 4;

        var activeInScope = cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId)
            .Where(x => string.Equals(x.EntryKind, "air_lesson", StringComparison.Ordinal) &&
                        string.Equals(
                            string.Equals(x.Scope, "private", StringComparison.OrdinalIgnoreCase) ? "private" : "group",
                            targetScope,
                            StringComparison.Ordinal) &&
                        x.Approval == ApprovalStatus.Approved)
            .ToList();

        if (activeInScope.Count <= cap)
        {
            return;
        }

        activeInScope.Sort((a, b) =>
        {
            int cmp = a.LastRemindedAtTs.CompareTo(b.LastRemindedAtTs);
            if (cmp != 0) return cmp;
            int aSelf = string.Equals(a.LogicalKey, approved.LogicalKey, StringComparison.Ordinal) ? 1 : 0;
            int bSelf = string.Equals(b.LogicalKey, approved.LogicalKey, StringComparison.Ordinal) ? 1 : 0;
            cmp = aSelf.CompareTo(bSelf);
            return cmp != 0 ? cmp : a.RowId.CompareTo(b.RowId);
        });

        int evictCount = activeInScope.Count - cap;
        for (int i = 0; i < evictCount; i++)
        {
            ProspectiveLedgerRow oldest = activeInScope[i];
            await cowStore.RetireAsync(oldest.LogicalKey, headNodeId, ct).ConfigureAwait(false);
            var superseded = oldest with
            {
                RowId = 0,
                BornNodeId = headNodeId,
                RetiredAtNodeId = headNodeId,
                Status = "superseded",
                Approval = ApprovalStatus.Superseded
            };
            await cowStore.AppendAsync(superseded, ct).ConfigureAwait(false);
        }
    }

    private static ImmutableArray<uint> AppendProvenance(ImmutableArray<uint> existing, uint headNodeId)
    {
        if (existing.IsDefaultOrEmpty) return [headNodeId];
        return existing.Contains(headNodeId) ? existing : existing.Add(headNodeId);
    }
}
