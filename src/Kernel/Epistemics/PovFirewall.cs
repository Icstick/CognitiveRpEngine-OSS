using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;

namespace CognitiveRp.Kernel.Epistemics;

public sealed record DisclosureOutcome(
    bool WasAuthorizedSource,
    CowRecordHeader CreatedTargetRow,
    DisclosureRecord? DisclosureRecord);

public static class PovFirewall
{
    public const string PublicWorldAudience = "*";
    public const int MaxFlashbackPromotions = 4;

    /// <summary>
    /// Axiom 1 + Axiom 2:
    /// Admit(r, V, head) &lt;=&gt; V != empty AND r.RowId in VisibleRowBitmap(head) AND (forall v in V, v in A_eff(r)) AND not Revoked(r, v).
    /// When viewers or presentCast is empty, fails closed to public_world constants only.
    /// </summary>
    public static bool Admit(
        CowRecordHeader record,
        ImmutableArray<string> viewers,
        ImmutableRowBitmap visibleRowBitmap,
        ImmutableArray<string> presentCast,
        IReadOnlySet<(uint RowId, string ActorId)>? revocations = null)
    {
        if (!visibleRowBitmap.Contains(record.RowId))
        {
            return false;
        }

        if (viewers.IsDefaultOrEmpty)
        {
            return IsPublicWorldRecord(record);
        }

        if (presentCast.IsDefaultOrEmpty)
        {
            return IsPublicWorldRecord(record);
        }

        ImmutableArray<string> effectiveAudience = GetEffectiveAudience(record);
        if (effectiveAudience.Contains(PublicWorldAudience, StringComparer.Ordinal))
        {
            return true;
        }

        foreach (string viewer in viewers)
        {
            if (string.IsNullOrWhiteSpace(viewer) || !effectiveAudience.Contains(viewer, StringComparer.Ordinal))
            {
                return false;
            }
            if (revocations is not null && revocations.Contains((record.RowId, viewer)))
            {
                return false;
            }
        }

        return true;
    }

    public static IReadOnlyList<TRow> FilterVisible<TRow>(
        IEnumerable<TRow> records,
        ImmutableArray<string> viewers,
        ImmutableRowBitmap visibleRowBitmap,
        ImmutableArray<string> presentCast,
        IReadOnlySet<(uint RowId, string ActorId)>? revocations = null)
        where TRow : CowRecordHeader
    {
        var admitted = new List<TRow>();
        foreach (TRow row in records)
        {
            if (Admit(row, viewers, visibleRowBitmap, presentCast, revocations))
            {
                admitted.Add(row);
            }
        }
        return admitted;
    }

    /// <summary>
    /// Filters TurnEnvelope spans for a specific viewer applying Axiom 1, Axiom 2 (empty PresentCast => public-only),
    /// Axiom 5 (omits private thoughts of others, never emits Pink Elephant text),
    /// and SceneSpatialFrameRow occlusion/distance collapse.
    /// </summary>
    public static IReadOnlyList<ChannelSpan> FilterEnvelopeSpansForViewer(
        TurnEnvelope envelope,
        string viewerActorId,
        SceneSpatialFrameRow? spatialFrame = null)
    {
        if (string.IsNullOrWhiteSpace(viewerActorId) || envelope.PresentCast.IsDefaultOrEmpty)
        {
            // Axiom 2 Fail-Closed: return only public speech & NarratorOoc (public_world)
            return
            [
                .. envelope.Spans.Where(s =>
                    s.Channel is ChannelKind.PublicSpeech or ChannelKind.NarratorOoc)
            ];
        }

        ProximityBand? proximity = ResolvePairwiseProximity(spatialFrame, envelope.SpeakerId, viewerActorId);
        var visible = new List<ChannelSpan>(envelope.Spans.Length);

        foreach (ChannelSpan span in envelope.Spans)
        {
            switch (span.Channel)
            {
                case ChannelKind.NarratorOoc:
                    visible.Add(span);
                    break;

                case ChannelKind.PublicSpeech:
                    if (proximity == ProximityBand.OccludedSubZone)
                    {
                        // Still audible if enclosed unless explicit auditory occlusion, keep public speech
                        visible.Add(span);
                    }
                    else
                    {
                        visible.Add(span);
                    }
                    break;

                case ChannelKind.ObservableAction:
                    // Spatial occlusion: OccludedSubZone drops visual ObservableAction for viewer
                    if (proximity == ProximityBand.OccludedSubZone &&
                        !string.Equals(envelope.SpeakerId, viewerActorId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    visible.Add(span);
                    break;

                case ChannelKind.ObservableTrace:
                    visible.Add(span);
                    break;

                case ChannelKind.Whisper:
                    if (string.Equals(envelope.SpeakerId, viewerActorId, StringComparison.Ordinal) ||
                        (!span.AudienceScope.IsDefaultOrEmpty && span.AudienceScope.Contains(viewerActorId, StringComparer.Ordinal)))
                    {
                        // Spatial distance check: if >= AcrossSpace, unamplified Whisper collapses to ObservableTrace without secret text
                        if (proximity is >= ProximityBand.AcrossSpace &&
                            !string.Equals(envelope.SpeakerId, viewerActorId, StringComparison.Ordinal))
                        {
                            visible.Add(span with
                            {
                                Channel = ChannelKind.ObservableTrace,
                                Text = "（压低声音对旁人说了些什么，距离过远未能听清）",
                                RedactedTraceRef = span.SpanId
                            });
                        }
                        else
                        {
                            visible.Add(span);
                        }
                    }
                    else
                    {
                        // Non-audience present cast sees only trace, never secret text
                        visible.Add(span with
                        {
                            Channel = ChannelKind.ObservableTrace,
                            Text = "（低声耳语了几句）",
                            AudienceScope = envelope.PresentCast,
                            RedactedTraceRef = span.SpanId
                        });
                    }
                    break;

                case ChannelKind.PrivateThought:
                    if (string.Equals(envelope.SpeakerId, viewerActorId, StringComparison.Ordinal))
                    {
                        visible.Add(span);
                    }
                    // Axiom 5: physically omit other actors' PrivateThought (Zero Pink Elephant)
                    break;
            }
        }

        return visible;
    }

    /// <summary>
    /// Axiom 3: Audience Intersection Inheritance for derived summaries/consolidations.
    /// Returns intersection of all source audiences; if empty, caller must partition by equivalence class first.
    /// </summary>
    public static ImmutableArray<string> IntersectAudiences(IEnumerable<CowRecordHeader> sources)
    {
        HashSet<string>? intersection = null;
        bool hasPublicWildcardAll = true;

        foreach (CowRecordHeader src in sources)
        {
            ImmutableArray<string> aud = GetEffectiveAudience(src);
            if (aud.Contains(PublicWorldAudience, StringComparer.Ordinal))
            {
                continue;
            }
            hasPublicWildcardAll = false;

            if (intersection is null)
            {
                intersection = new HashSet<string>(aud, StringComparer.Ordinal);
            }
            else
            {
                intersection.IntersectWith(aud);
            }
        }

        if (hasPublicWildcardAll)
        {
            return [PublicWorldAudience];
        }

        if (intersection is null || intersection.Count == 0)
        {
            return ImmutableArray<string>.Empty;
        }

        return [.. intersection.OrderBy(x => x, StringComparer.Ordinal)];
    }

    public static IReadOnlyDictionary<string, List<TRow>> PartitionByAudienceEquivalence<TRow>(IEnumerable<TRow> rows)
        where TRow : CowRecordHeader
    {
        var groups = new Dictionary<string, List<TRow>>(StringComparer.Ordinal);
        foreach (TRow row in rows)
        {
            ImmutableArray<string> aud = GetEffectiveAudience(row);
            string key = string.Join("|", aud.OrderBy(x => x, StringComparer.Ordinal));
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
            }
            list.Add(row);
        }
        return groups;
    }

    /// <summary>
    /// Axiom 4: Explicit Disclosure Copy-on-Tell.
    /// Validates toldByActorId in A_eff(sourceRow). Never expands sourceRow's AudienceScope.
    /// </summary>
    public static DisclosureOutcome DiscloseCopyOnTell(
        CowRecordHeader sourceRow,
        string toldByActorId,
        string recipientActorId,
        uint disclosedAtNodeId,
        string accuracyMode,
        string spokenContent,
        IStaticTextEmbedder? embedder = null)
    {
        ImmutableArray<string> sourceAudience = GetEffectiveAudience(sourceRow);
        bool authorized = sourceAudience.Contains(PublicWorldAudience, StringComparer.Ordinal) ||
                          sourceAudience.Contains(toldByActorId, StringComparer.Ordinal);

        if (!authorized)
        {
            // Unauthorized teller cannot leak sourceRow: create an unlinked InferredHypothesis for recipient
            string hypKey = $"fact:h:{Blake3Hasher.HashHex16($"{recipientActorId}:hyp:{disclosedAtNodeId}:{spokenContent}")}";
            ImmutableArray<Half> semVec = EmbedText(spokenContent, embedder);
            var hypRow = new LifecycleFactRow(
                RowId: 0,
                LogicalKey: hypKey,
                BornNodeId: disclosedAtNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: [disclosedAtNodeId],
                OwnerPov: recipientActorId,
                AudienceScope: [recipientActorId],
                SourceTag: new SourceMonitoringTag(EpistemicMode.InferredHypothesis, null, 0.35f),
                FactText: spokenContent,
                Entities: ImmutableArray<string>.Empty,
                SupersedesKey: null,
                ContradictsKeys: ImmutableArray<string>.Empty,
                StateView: LifecycleStateView.Current,
                SupportCount: 1,
                Confidence: 0.35f,
                StaticSemVec256: semVec);

            return new DisclosureOutcome(false, hypRow, null);
        }

        float conf = accuracyMode switch
        {
            "verbatim" => 0.90f,
            "partial" => 0.70f,
            _ => 0.55f
        };

        string targetKey = sourceRow is SensoryEskRow
            ? $"esk:h:{Blake3Hasher.HashHex16($"{recipientActorId}:told:{disclosedAtNodeId}:{spokenContent}")}"
            : $"fact:h:{Blake3Hasher.HashHex16($"{recipientActorId}:told:{disclosedAtNodeId}:{spokenContent}")}";

        var targetAudience = string.Equals(toldByActorId, recipientActorId, StringComparison.Ordinal)
            ? ImmutableArray.Create(recipientActorId)
            : ImmutableArray.Create(recipientActorId, toldByActorId);

        var sourceTag = new SourceMonitoringTag(EpistemicMode.ToldByOther, toldByActorId, conf);
        ImmutableArray<Half> vec = EmbedText(spokenContent, embedder);

        CowRecordHeader created = sourceRow switch
        {
            SensoryEskRow origEsk => new SensoryEskRow(
                RowId: 0,
                LogicalKey: targetKey,
                BornNodeId: disclosedAtNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: [disclosedAtNodeId],
                OwnerPov: recipientActorId,
                AudienceScope: targetAudience,
                SourceTag: sourceTag,
                TactileCues: ImmutableArray<string>.Empty,
                OlfactoryCues: ImmutableArray<string>.Empty,
                ThermalCues: ImmutableArray<string>.Empty,
                AuditorySilenceCues: ImmutableArray<string>.Empty,
                MicroSceneEvidence: spokenContent.Length <= 60 ? spokenContent : spokenContent[..60],
                VerbatimQuote: spokenContent,
                LinkedTotemIds: ImmutableArray<string>.Empty,
                EncStateVec: origEsk.EncStateVec,
                StaticSemVec256: vec,
                ArousalNorm: origEsk.ArousalNorm * 0.7f,
                Valence: origEsk.Valence,
                UnresolvedConflict: origEsk.UnresolvedConflict,
                BaseHalfLifeSeconds: origEsk.BaseHalfLifeSeconds,
                StcRescueBoost: 0f,
                DecayTier: origEsk.DecayTier),

            _ => new LifecycleFactRow(
                RowId: 0,
                LogicalKey: targetKey,
                BornNodeId: disclosedAtNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: [disclosedAtNodeId],
                OwnerPov: recipientActorId,
                AudienceScope: targetAudience,
                SourceTag: sourceTag,
                FactText: spokenContent,
                Entities: ImmutableArray<string>.Empty,
                SupersedesKey: null,
                ContradictsKeys: ImmutableArray<string>.Empty,
                StateView: LifecycleStateView.Current,
                SupportCount: 1,
                Confidence: conf,
                StaticSemVec256: vec)
        };

        var disclosure = new DisclosureRecord(
            DisclosureId: $"disc_{Guid.NewGuid():N}",
            SourceLogicalKey: sourceRow.LogicalKey,
            ToldByActorId: toldByActorId,
            RecipientActorId: recipientActorId,
            DisclosedAtNodeId: disclosedAtNodeId,
            AccuracyMode: accuracyMode,
            SpokenContent: spokenContent,
            CreatedTargetRowKey: targetKey);

        return new DisclosureOutcome(true, created, disclosure);
    }

    /// <summary>
    /// Axiom 5 Stanislavski framing for PretendUnaware:
    /// Emits positive first-person behavioral motivation ONLY when OwnerPov knows the secret.
    /// </summary>
    public static IReadOnlyList<string> RenderPretendUnawareLocks(
        IEnumerable<DyadicBeliefFrameRow> beliefs,
        string viewerActorId)
    {
        var lines = new List<string>();
        foreach (DyadicBeliefFrameRow b in beliefs)
        {
            if (string.Equals(b.OwnerPov, viewerActorId, StringComparison.Ordinal) &&
                b.Stance == SecondOrderStance.PretendUnaware &&
                b.ShatteredByNodeId is null)
            {
                string motive = string.IsNullOrWhiteSpace(b.ConcealmentMotive) ? "分寸所在" : b.ConcealmentMotive;
                lines.Add($"【心照不宣】你私下已察觉「{b.PropositionSummary}」，但她还以为你毫不知情；因「{motive}」，此刻绝不点破原词，只在动作分寸上留一点余地。");
            }
        }
        return lines;
    }

    /// <summary>
    /// Collapse Flashback: O(1) promotes up to 4 AnchoredEskLogicalKeys to Tier-2 P2 when ShatteredByNodeId == headNodeId.
    /// </summary>
    public static ImmutableArray<string> GetCollapseFlashbackPromotedKeys(
        IEnumerable<DyadicBeliefFrameRow> beliefs,
        uint headNodeId,
        string viewerActorId)
    {
        var keys = new List<string>(MaxFlashbackPromotions);
        foreach (DyadicBeliefFrameRow b in beliefs)
        {
            if (string.Equals(b.OwnerPov, viewerActorId, StringComparison.Ordinal) &&
                b.ShatteredByNodeId == headNodeId &&
                !b.AnchoredEskLogicalKeys.IsDefaultOrEmpty)
            {
                foreach (string k in b.AnchoredEskLogicalKeys)
                {
                    if (!keys.Contains(k, StringComparer.Ordinal))
                    {
                        keys.Add(k);
                        if (keys.Count >= MaxFlashbackPromotions)
                        {
                            return [.. keys];
                        }
                    }
                }
            }
        }
        return [.. keys];
    }

    public static ImmutableArray<string> GetEffectiveAudience(CowRecordHeader record) => record switch
    {
        SensoryEskRow esk => esk.AudienceScope.IsDefaultOrEmpty ? [esk.OwnerPov] : esk.AudienceScope,
        LifecycleFactRow lf => lf.AudienceScope.IsDefaultOrEmpty ? [lf.OwnerPov] : lf.AudienceScope,
        IfThenScriptRow it => [it.OwnerPov],
        DyadicBeliefFrameRow db => [db.OwnerPov],
        CharacterArcStateRow arc => [arc.CharacterId],
        SharedTotemRow totem => totem.CoOwners.IsDefaultOrEmpty ? [PublicWorldAudience] : totem.CoOwners,
        ProspectiveLedgerRow ledger => string.Equals(ledger.Scope, "public_world", StringComparison.OrdinalIgnoreCase)
            ? [PublicWorldAudience]
            : [ledger.Scope],
        SceneSpatialFrameRow or StoryletReadinessRow or OffScreenClockRow => [PublicWorldAudience],
        _ => ImmutableArray<string>.Empty
    };

    private static bool IsPublicWorldRecord(CowRecordHeader record)
    {
        ImmutableArray<string> aud = GetEffectiveAudience(record);
        return aud.Contains(PublicWorldAudience, StringComparer.Ordinal);
    }

    private static ProximityBand? ResolvePairwiseProximity(
        SceneSpatialFrameRow? spatial,
        string speakerId,
        string viewerId)
    {
        if (spatial is null || spatial.PairwiseProximity is null)
        {
            return null;
        }
        if (spatial.PairwiseProximity.TryGetValue($"{speakerId}|{viewerId}", out ProximityBand p1))
        {
            return p1;
        }
        if (spatial.PairwiseProximity.TryGetValue($"{viewerId}|{speakerId}", out ProximityBand p2))
        {
            return p2;
        }
        return null;
    }

    private static ImmutableArray<Half> EmbedText(string text, IStaticTextEmbedder? embedder)
    {
        if (embedder is null)
        {
            return ImmutableArray<Half>.Empty;
        }
        Span<Half> buf = stackalloc Half[StaticTextEmbedder.EmbeddingDim];
        embedder.Embed256(text, buf);
        return [.. buf.ToArray()];
    }
}
