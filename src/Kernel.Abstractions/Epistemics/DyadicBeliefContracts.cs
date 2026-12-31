using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Abstractions.Epistemics;

/// <summary>H4 Hook: 2nd-order dyadic belief frame supporting PretendUnaware + collapse flashback.</summary>
public sealed record DyadicBeliefFrameRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string OwnerPov,
    string CounterpartId,
    string PropositionSummary,
    SecondOrderStance Stance,
    float Conviction,
    string? ConcealmentMotive,
    ImmutableArray<string> AnchoredEskLogicalKeys,
    uint? ShatteredByNodeId = null,
    string? ReappraisedMeaning = null)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);
