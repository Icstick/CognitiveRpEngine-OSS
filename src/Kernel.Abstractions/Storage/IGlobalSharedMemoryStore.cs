using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;

namespace CognitiveRp.Kernel.Abstractions.Storage;

/// <summary>
/// Cross-session read-only global ledger rule (strictly limited to 'taboo' and 'air_lesson').
/// Private promises and nudges are forbidden by invariant.
/// </summary>
public sealed record GlobalLedgerRuleEntry(
    string RuleKey,
    string EntryKind,
    string Scope,
    string Content,
    string Status,
    ApprovalStatus Approval,
    double CreatedAtTs,
    double UpdatedAtTs,
    string Reason = "");

/// <summary>
/// Explicitly Owner-approved public-safe fact exposed read-only to SocialGroup sessions.
/// Empty by default; can only be populated via explicit admin opt-in.
/// </summary>
public sealed record PublicWhitelistedFactEntry(
    string LogicalKey,
    Guid SourceSessionId,
    string CharacterId,
    string FactText,
    ImmutableArray<string> Entities,
    bool Enabled,
    double ApprovedAtTs);

public interface IGlobalSharedMemoryStore
{
    IReadOnlyList<GlobalLedgerRuleEntry> ListGlobalRules(string? entryKind = null, bool onlyApproved = false);

    ValueTask<GlobalLedgerRuleEntry> UpsertGlobalRuleAsync(
        string entryKind,
        string scope,
        string content,
        ApprovalStatus approval,
        double nowTs,
        string reason = "",
        string? ruleKey = null,
        CancellationToken ct = default);

    ValueTask<bool> DeleteOrRevokeGlobalRuleAsync(string ruleKey, CancellationToken ct = default);

    IReadOnlyList<PublicWhitelistedFactEntry> ListWhitelistedFacts(bool onlyEnabled = false);

    ValueTask<PublicWhitelistedFactEntry> UpsertWhitelistedFactAsync(
        string logicalKey,
        Guid sourceSessionId,
        string characterId,
        string factText,
        ImmutableArray<string> entities,
        bool enabled,
        double nowTs,
        CancellationToken ct = default);

    ValueTask<bool> RemoveWhitelistedFactAsync(string logicalKey, CancellationToken ct = default);
}
