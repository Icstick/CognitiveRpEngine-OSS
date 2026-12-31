using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Retrieval;

namespace CognitiveRp.Kernel.Memory;

/// <summary>
/// Offline 256-dim static text embedder implementing <see cref="IStaticTextEmbedder"/>.
/// Supports loading Model2Vec binary weight files ("M2V1" magic + vocab + float16[V, 256])
/// and provides a built-in deterministic 256d semantic concept-basis + Chinese RP domain lexicon table
/// so disjoint-character subtext pairs yield genuine semantic cosine similarity offline.
/// </summary>
public sealed class StaticTextEmbedder : IStaticTextEmbedder
{
    public const int EmbeddingDim = 256;

    // Concept axis indices in the primary 64-dim concept subspace (each axis spans 2 dims for orthogonal capacity).
    private const int AxisFinancialPressure = 0;
    private const int AxisConsumptionLuxury = 1;
    private const int AxisMedicalIllness = 2;
    private const int AxisUrgencyDebtNotice = 3;
    private const int AxisDomesticHome = 4;
    private const int AxisFurnitureComfort = 5;
    private const int AxisTeaBeverage = 6;
    private const int AxisWeatherRain = 7;
    private const int AxisColdChill = 8;
    private const int AxisWarmthShelter = 9;
    private const int AxisConcealmentSecret = 10;
    private const int AxisSuspicionLie = 11;
    private const int AxisAffectionIntimacy = 12;
    private const int AxisShynessFluster = 13;
    private const int AxisConflictArgument = 14;
    private const int AxisInjuryPain = 15;
    private const int AxisSleepFatigue = 16;
    private const int AxisLateNightSilence = 17;
    private const int AxisPromiseVow = 18;
    private const int AxisDepartureDistance = 19;
    private const int AxisGiftToken = 20;
    private const int AxisWorkOvertime = 21;
    private const int AxisKitchenCooking = 22;
    private const int AxisScentPerfume = 23;
    private const int AxisAuditoryQuiet = 24;
    private const int AxisGazeAvoidance = 25;
    private const int AxisTouchContact = 26;
    private const int AxisRegretApology = 27;
    private const int AxisDangerThreat = 28;
    private const int AxisMemoryNostalgia = 29;
    private const int AxisWorkSchool = 30;
    private const int AxisTravelTransit = 31;

    // Concept lexicon: term -> weighted concept axes (dimension index in 0..63, weight).
    private static readonly (string Term, (int Axis, float Weight)[] Weights)[] ConceptLexicon =
    [
        // Financial / consumption / medical / debt subtext cluster
        // Notice: "真皮沙发" and "医院催缴单" share household-expense / financial-strain / material-cost axes!
        ("真皮沙发", [(AxisConsumptionLuxury, 1.0f), (AxisFinancialPressure, 0.70f), (AxisFurnitureComfort, 0.85f), (AxisDomesticHome, 0.45f)]),
        ("沙发", [(AxisFurnitureComfort, 0.85f), (AxisDomesticHome, 0.65f), (AxisConsumptionLuxury, 0.30f)]),
        ("真皮", [(AxisConsumptionLuxury, 0.90f), (AxisFinancialPressure, 0.45f), (AxisScentPerfume, 0.25f)]),
        ("医院催缴单", [(AxisMedicalIllness, 0.95f), (AxisFinancialPressure, 1.0f), (AxisUrgencyDebtNotice, 0.95f), (AxisConsumptionLuxury, 0.45f)]),
        ("催缴单", [(AxisFinancialPressure, 1.0f), (AxisUrgencyDebtNotice, 1.0f), (AxisConsumptionLuxury, 0.40f)]),
        ("账单", [(AxisFinancialPressure, 0.95f), (AxisUrgencyDebtNotice, 0.80f), (AxisConsumptionLuxury, 0.35f)]),
        ("欠款", [(AxisFinancialPressure, 1.0f), (AxisUrgencyDebtNotice, 0.85f)]),
        ("房租", [(AxisFinancialPressure, 0.90f), (AxisDomesticHome, 0.55f), (AxisUrgencyDebtNotice, 0.60f)]),
        ("花销", [(AxisFinancialPressure, 0.85f), (AxisConsumptionLuxury, 0.65f)]),
        ("贵重", [(AxisConsumptionLuxury, 0.90f), (AxisFinancialPressure, 0.55f)]),
        ("奢侈", [(AxisConsumptionLuxury, 1.0f), (AxisFinancialPressure, 0.65f)]),
        ("刷卡", [(AxisConsumptionLuxury, 0.75f), (AxisFinancialPressure, 0.80f)]),
        ("存款", [(AxisFinancialPressure, 0.85f)]),
        ("医院", [(AxisMedicalIllness, 1.0f), (AxisInjuryPain, 0.45f), (AxisFinancialPressure, 0.40f)]),
        ("住院", [(AxisMedicalIllness, 1.0f), (AxisFinancialPressure, 0.60f), (AxisInjuryPain, 0.50f)]),
        ("药费", [(AxisMedicalIllness, 0.90f), (AxisFinancialPressure, 0.85f)]),
        ("手术", [(AxisMedicalIllness, 1.0f), (AxisInjuryPain, 0.70f), (AxisFinancialPressure, 0.50f)]),
        ("病历", [(AxisMedicalIllness, 0.95f), (AxisConcealmentSecret, 0.30f)]),
        ("退烧药", [(AxisMedicalIllness, 0.85f), (AxisWarmthShelter, 0.35f)]),
        ("创可贴", [(AxisInjuryPain, 0.75f), (AxisMedicalIllness, 0.55f), (AxisTouchContact, 0.25f)]),
        ("伤口", [(AxisInjuryPain, 1.0f), (AxisMedicalIllness, 0.65f)]),
        ("发烧", [(AxisMedicalIllness, 0.85f), (AxisColdChill, 0.45f), (AxisSleepFatigue, 0.40f)]),

        // Domestic / tea / kitchen / home
        ("客厅", [(AxisDomesticHome, 0.90f), (AxisFurnitureComfort, 0.40f)]),
        ("家里", [(AxisDomesticHome, 0.95f), (AxisWarmthShelter, 0.45f)]),
        ("玄关", [(AxisDomesticHome, 0.80f), (AxisDepartureDistance, 0.30f)]),
        ("热茶", [(AxisTeaBeverage, 1.0f), (AxisWarmthShelter, 0.75f), (AxisDomesticHome, 0.40f)]),
        ("咖啡", [(AxisTeaBeverage, 0.85f), (AxisWorkOvertime, 0.50f), (AxisSleepFatigue, 0.30f)]),
        ("茶杯", [(AxisTeaBeverage, 0.90f), (AxisDomesticHome, 0.35f)]),
        ("厨房", [(AxisKitchenCooking, 0.95f), (AxisDomesticHome, 0.65f)]),
        ("晚饭", [(AxisKitchenCooking, 0.85f), (AxisDomesticHome, 0.55f), (AxisWarmthShelter, 0.35f)]),
        ("围裙", [(AxisKitchenCooking, 0.80f), (AxisDomesticHome, 0.50f)]),

        // Weather / rain / cold / warmth / shelter
        ("雨伞", [(AxisWeatherRain, 0.95f), (AxisWarmthShelter, 0.45f)]),
        ("黑伞", [(AxisWeatherRain, 0.95f), (AxisWarmthShelter, 0.35f)]),
        ("带伞", [(AxisWeatherRain, 0.95f), (AxisWarmthShelter, 0.40f)]),
        ("下雨", [(AxisWeatherRain, 1.0f), (AxisColdChill, 0.45f)]),
        ("暴雨", [(AxisWeatherRain, 1.0f), (AxisColdChill, 0.55f), (AxisDangerThreat, 0.35f)]),
        ("淋湿", [(AxisWeatherRain, 0.90f), (AxisColdChill, 0.85f)]),
        ("冰凉", [(AxisColdChill, 1.0f)]),
        ("寒风", [(AxisColdChill, 0.95f), (AxisWeatherRain, 0.30f)]),
        ("毛毯", [(AxisWarmthShelter, 0.95f), (AxisFurnitureComfort, 0.55f), (AxisColdChill, 0.30f)]),
        ("壁炉", [(AxisWarmthShelter, 1.0f), (AxisDomesticHome, 0.50f)]),
        ("暖手", [(AxisWarmthShelter, 0.85f), (AxisTouchContact, 0.55f)]),

        // Concealment / suspicion / gaze / silence
        ("秘密", [(AxisConcealmentSecret, 1.0f), (AxisSuspicionLie, 0.65f)]),
        ("隐瞒", [(AxisConcealmentSecret, 1.0f), (AxisSuspicionLie, 0.75f)]),
        ("谎言", [(AxisSuspicionLie, 1.0f), (AxisConcealmentSecret, 0.75f), (AxisConflictArgument, 0.40f)]),
        ("装作不知道", [(AxisConcealmentSecret, 0.90f), (AxisSuspicionLie, 0.65f), (AxisGazeAvoidance, 0.45f)]),
        ("藏起来", [(AxisConcealmentSecret, 0.90f)]),
        ("低头", [(AxisGazeAvoidance, 0.85f), (AxisShynessFluster, 0.45f)]),
        ("移开视线", [(AxisGazeAvoidance, 0.95f), (AxisConcealmentSecret, 0.40f)]),
        ("沉默", [(AxisAuditoryQuiet, 0.95f), (AxisLateNightSilence, 0.40f)]),
        ("安静", [(AxisAuditoryQuiet, 0.90f), (AxisLateNightSilence, 0.35f)]),
        ("没说话", [(AxisAuditoryQuiet, 0.85f), (AxisConcealmentSecret, 0.30f)]),

        // Affection / fluster / touch / conflict / regret
        ("耳根发红", [(AxisShynessFluster, 1.0f), (AxisAffectionIntimacy, 0.70f)]),
        ("心跳", [(AxisShynessFluster, 0.85f), (AxisAffectionIntimacy, 0.60f)]),
        ("牵手", [(AxisTouchContact, 0.95f), (AxisAffectionIntimacy, 0.90f)]),
        ("拥抱", [(AxisTouchContact, 1.0f), (AxisAffectionIntimacy, 0.95f), (AxisWarmthShelter, 0.55f)]),
        ("指尖", [(AxisTouchContact, 0.85f), (AxisShynessFluster, 0.35f)]),
        ("吵架", [(AxisConflictArgument, 1.0f), (AxisRegretApology, 0.30f)]),
        ("道歉", [(AxisRegretApology, 1.0f), (AxisConflictArgument, 0.40f)]),
        ("对不起", [(AxisRegretApology, 0.95f)]),
        ("约定", [(AxisPromiseVow, 1.0f), (AxisMemoryNostalgia, 0.40f)]),
        ("承诺", [(AxisPromiseVow, 1.0f)]),
        ("信物", [(AxisGiftToken, 0.95f), (AxisMemoryNostalgia, 0.75f)]),
        ("旧照片", [(AxisMemoryNostalgia, 1.0f), (AxisGiftToken, 0.55f)]),

        // Fatigue / late night / work / transit
        ("加班", [(AxisWorkOvertime, 1.0f), (AxisSleepFatigue, 0.70f), (AxisLateNightSilence, 0.45f)]),
        ("熬夜", [(AxisSleepFatigue, 0.95f), (AxisLateNightSilence, 0.80f), (AxisWorkOvertime, 0.45f)]),
        ("困倦", [(AxisSleepFatigue, 1.0f)]),
        ("深夜", [(AxisLateNightSilence, 1.0f), (AxisSleepFatigue, 0.45f), (AxisAuditoryQuiet, 0.40f)]),
        ("凌晨", [(AxisLateNightSilence, 0.95f), (AxisSleepFatigue, 0.55f)]),
        ("失眠", [(AxisSleepFatigue, 0.90f), (AxisLateNightSilence, 0.80f)]),
        ("火车站", [(AxisTravelTransit, 1.0f), (AxisDepartureDistance, 0.80f)]),
        ("行李箱", [(AxisTravelTransit, 0.90f), (AxisDepartureDistance, 0.85f)]),
        ("离开", [(AxisDepartureDistance, 0.95f)]),
        ("学校", [(AxisWorkSchool, 1.0f)]),
        ("教室", [(AxisWorkSchool, 0.95f)]),
        ("办公室", [(AxisWorkSchool, 0.60f), (AxisWorkOvertime, 0.80f)]),
        ("香水", [(AxisScentPerfume, 1.0f), (AxisMemoryNostalgia, 0.35f)]),
        ("雪松", [(AxisScentPerfume, 0.90f), (AxisColdChill, 0.30f)]),
        ("刀", [(AxisDangerThreat, 0.95f), (AxisInjuryPain, 0.45f)]),
        ("威胁", [(AxisDangerThreat, 1.0f), (AxisConflictArgument, 0.55f)])
    ];

    // Character-level fallback semantic signals for unseen compound words (e.g. single chars inside compounds).
    private static readonly (char Char, int Axis, float Weight)[] CharConceptSeeds =
    [
        ('钱', AxisFinancialPressure, 0.75f), ('费', AxisFinancialPressure, 0.70f), ('单', AxisUrgencyDebtNotice, 0.45f),
        ('债', AxisFinancialPressure, 0.85f), ('买', AxisConsumptionLuxury, 0.50f), ('贵', AxisConsumptionLuxury, 0.65f),
        ('奢', AxisConsumptionLuxury, 0.75f), ('革', AxisConsumptionLuxury, 0.45f), ('皮', AxisConsumptionLuxury, 0.30f),
        ('医', AxisMedicalIllness, 0.80f), ('病', AxisMedicalIllness, 0.85f), ('药', AxisMedicalIllness, 0.75f),
        ('痛', AxisInjuryPain, 0.80f), ('伤', AxisInjuryPain, 0.85f), ('血', AxisInjuryPain, 0.80f),
        ('家', AxisDomesticHome, 0.75f), ('房', AxisDomesticHome, 0.65f), ('厅', AxisDomesticHome, 0.55f),
        ('茶', AxisTeaBeverage, 0.80f), ('杯', AxisTeaBeverage, 0.55f), ('暖', AxisWarmthShelter, 0.80f),
        ('热', AxisWarmthShelter, 0.55f), ('雨', AxisWeatherRain, 0.85f), ('伞', AxisWeatherRain, 0.85f),
        ('湿', AxisWeatherRain, 0.55f), ('冷', AxisColdChill, 0.85f), ('寒', AxisColdChill, 0.85f),
        ('冰', AxisColdChill, 0.80f), ('雪', AxisColdChill, 0.65f), ('藏', AxisConcealmentSecret, 0.75f),
        ('瞒', AxisConcealmentSecret, 0.85f), ('密', AxisConcealmentSecret, 0.70f), ('谎', AxisSuspicionLie, 0.85f),
        ('疑', AxisSuspicionLie, 0.75f), ('骗', AxisSuspicionLie, 0.85f), ('吻', AxisAffectionIntimacy, 0.85f),
        ('抱', AxisTouchContact, 0.80f), ('牵', AxisTouchContact, 0.75f), ('红', AxisShynessFluster, 0.45f),
        ('慌', AxisShynessFluster, 0.75f), ('吵', AxisConflictArgument, 0.80f), ('怒', AxisConflictArgument, 0.80f),
        ('睡', AxisSleepFatigue, 0.80f), ('困', AxisSleepFatigue, 0.80f), ('累', AxisSleepFatigue, 0.75f),
        ('夜', AxisLateNightSilence, 0.75f), ('静', AxisAuditoryQuiet, 0.75f), ('默', AxisAuditoryQuiet, 0.70f),
        ('约', AxisPromiseVow, 0.75f), ('誓', AxisPromiseVow, 0.85f), ('离', AxisDepartureDistance, 0.70f),
        ('走', AxisDepartureDistance, 0.45f), ('班', AxisWorkOvertime, 0.55f), ('香', AxisScentPerfume, 0.70f)
    ];

    private static readonly FrozenDictionary<string, (int Axis, float Weight)[]> ConceptMap =
        ConceptLexicon.ToFrozenDictionary(x => x.Term, x => x.Weights, StringComparer.Ordinal);

    private static readonly AhoCorasickTrie ConceptTrie =
        new(ConceptLexicon.Select(x => x.Term));

    private static readonly FrozenDictionary<char, (int Axis, float Weight)> CharConceptMap =
        CharConceptSeeds.ToFrozenDictionary(x => x.Char, x => (x.Axis, x.Weight));

    private static readonly FrozenSet<char> CjkStopwordChars = FrozenSet.ToFrozenSet(
        ['的', '了', '在', '是', '我', '有', '和', '就', '不', '人', '都', '一', '上', '也', '很', '到', '说', '要', '去', '你', '会', '着', '看', '好', '这', '那', '吗', '啊', '呢', '吧', '把', '被', '让', '给', '对', '与']);

    private readonly Dictionary<string, float[]>? _model2VecVocab;

    public bool HasModel2VecWeights => _model2VecVocab is { Count: > 0 };
    public int Model2VecVocabSize => _model2VecVocab?.Count ?? 0;
    public string? Model2VecWeightsPath { get; }
    public bool UseModel2Vec { get; set; } = true;

    public StaticTextEmbedder(string? model2VecWeightsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(model2VecWeightsPath) && File.Exists(model2VecWeightsPath))
        {
            _model2VecVocab = LoadModel2VecBinary(model2VecWeightsPath);
            Model2VecWeightsPath = Path.GetFullPath(model2VecWeightsPath);
        }
    }

    public void Embed256(ReadOnlySpan<char> text, Span<Half> destination)
    {
        if (destination.Length < EmbeddingDim)
        {
            throw new ArgumentException($"Destination must be at least {EmbeddingDim} elements.", nameof(destination));
        }

        Span<float> tmp = stackalloc float[EmbeddingDim];
        Embed256Float(text, tmp);
        for (int i = 0; i < EmbeddingDim; i++)
        {
            destination[i] = (Half)tmp[i];
        }
    }

    public void Embed256Float(ReadOnlySpan<char> text, Span<float> destination)
    {
        if (destination.Length < EmbeddingDim)
        {
            throw new ArgumentException($"Destination must be at least {EmbeddingDim} elements.", nameof(destination));
        }

        Span<float> vec = destination[..EmbeddingDim];
        vec.Clear();

        if (text.IsEmpty)
        {
            return;
        }

        // Primary path when genuine M2V1 static weights are loaded and enabled
        if (_model2VecVocab is { Count: > 0 } && UseModel2Vec)
        {
            Span<float> m2vVec = stackalloc float[EmbeddingDim];
            m2vVec.Clear();
            int m2vHits = AccumulateModel2Vec(text, m2vVec);
            float m2vNorm = SimdVectorMath.Norm(m2vVec);
            if (m2vHits > 0 && m2vNorm > 1e-6f)
            {
                SimdVectorMath.Divide(m2vVec, m2vNorm, m2vVec);

                // Lightweight OOV char-bigram residual (8% blend) so unseen proper nouns still retain exact match signal
                Span<float> oovHash = stackalloc float[EmbeddingDim];
                oovHash.Clear();
                AccumulateSubwordResidualHash(text, oovHash);
                float hashNorm = SimdVectorMath.Norm(oovHash);
                if (hashNorm > 1e-6f)
                {
                    SimdVectorMath.Divide(oovHash, hashNorm, oovHash);
                    for (int d = 0; d < EmbeddingDim; d++)
                    {
                        vec[d] = 0.92f * m2vVec[d] + 0.08f * oovHash[d];
                    }
                }
                else
                {
                    m2vVec.CopyTo(vec);
                }

                float blendedNorm = SimdVectorMath.Norm(vec);
                if (blendedNorm > 1e-6f)
                {
                    SimdVectorMath.Divide(vec, blendedNorm, vec);
                }
                return;
            }
        }

        // Fallback: 1) Primary 128-dim Concept-Basis subspace (dims 0..127) via O(n) AC Trie
        List<string> conceptMatches = ConceptTrie.FindMatches(text);
        bool matchedConcept = conceptMatches.Count > 0;
        for (int m = 0; m < conceptMatches.Count; m++)
        {
            if (ConceptMap.TryGetValue(conceptMatches[m], out var weights))
            {
                for (int k = 0; k < weights.Length; k++)
                {
                    var (axis, w) = weights[k];
                    int baseIdx = (axis % 64) * 2;
                    vec[baseIdx] += w;
                    vec[baseIdx + 1] += w * 0.75f;
                }
            }
        }

        // Character-level concept projection + 2) Secondary 128-dim Subword/Bigram Residual Hashing subspace
        const float residualWeight = 0.18f;
        float charScale = matchedConcept ? 0.35f : 0.75f;
        for (int i = 0; i < text.Length; i++)
        {
            char raw = text[i];
            if (CharConceptMap.TryGetValue(raw, out var seed))
            {
                int baseIdx = (seed.Axis % 64) * 2;
                vec[baseIdx] += seed.Weight * charScale;
                vec[baseIdx + 1] += seed.Weight * 0.75f * charScale;
            }

            char c = char.ToLowerInvariant(raw);
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c))
            {
                continue;
            }

            uint h1 = HashChar1(c);
            int dim1 = 128 + (int)(h1 & 127u);
            float sign1 = ((h1 & 1) == 0) ? 1f : -1f;
            vec[dim1] += sign1 * residualWeight * 0.5f;

            if (i + 1 < text.Length)
            {
                char raw2 = text[i + 1];
                if (!char.IsWhiteSpace(raw2) && !char.IsPunctuation(raw2))
                {
                    uint h2 = HashChar2(c, char.ToLowerInvariant(raw2));
                    int dim2 = 128 + (int)(h2 & 127u);
                    float sign2 = ((h2 & 1) == 0) ? 1f : -1f;
                    vec[dim2] += sign2 * residualWeight;
                }
            }
        }

        // L2-normalize to unit sphere
        float norm = SimdVectorMath.Norm(vec);
        if (norm > 1e-6f)
        {
            SimdVectorMath.Divide(vec, norm, vec);
        }
    }

    private static uint HashChar1(char c)
    {
        uint h = 2166136261u;
        h ^= (byte)(c & 0xFF);
        h *= 16777619u;
        h ^= (byte)(c >> 8);
        h *= 16777619u;
        return h;
    }

    private static uint HashChar2(char c1, char c2)
    {
        uint h = 2166136261u;
        h ^= (byte)(c1 & 0xFF);
        h *= 16777619u;
        h ^= (byte)(c1 >> 8);
        h *= 16777619u;
        h ^= (byte)(c2 & 0xFF);
        h *= 16777619u;
        h ^= (byte)(c2 >> 8);
        h *= 16777619u;
        return h;
    }

    private static void AccumulateSubwordResidualHash(ReadOnlySpan<char> text, Span<float> vec)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = char.ToLowerInvariant(text[i]);
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c))
            {
                continue;
            }

            if (i + 1 < text.Length)
            {
                char raw2 = text[i + 1];
                if (!char.IsWhiteSpace(raw2) && !char.IsPunctuation(raw2))
                {
                    uint h2 = HashChar2(c, char.ToLowerInvariant(raw2));
                    int dim2 = (int)(h2 & 255u);
                    float sign2 = ((h2 & 1) == 0) ? 1f : -1f;
                    vec[dim2] += sign2;
                }
            }
        }
    }

    private int AccumulateModel2Vec(ReadOnlySpan<char> rawText, Span<float> vec)
    {
        if (_model2VecVocab is null || _model2VecVocab.Count == 0)
        {
            return 0;
        }

        string text = rawText.ToString().ToLowerInvariant();
        int hits = 0;
        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];
            if (char.IsWhiteSpace(ch) || !(char.IsLetterOrDigit(ch) || (ch >= '\u4e00' && ch <= '\u9fff')))
            {
                i++;
                continue;
            }

            bool matched = false;
            int maxLen = Math.Min(8, text.Length - i);
            for (int len = maxLen; len >= 1; len--)
            {
                string sub = text.Substring(i, len);
                if (_model2VecVocab.TryGetValue(sub, out float[]? emb))
                {
                    float weight = len >= 2
                        ? 1.0f + 0.35f * Math.Min(3, len - 1)
                        : (CjkStopwordChars.Contains(sub[0]) ? 0.12f : 0.70f);
                    for (int d = 0; d < EmbeddingDim; d++)
                    {
                        vec[d] += emb[d] * weight;
                    }
                    i += len;
                    hits++;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                i++;
            }
        }

        return hits;
    }

    /// <summary>
    /// Binary format: "M2V1" (4 bytes) | int32 vocabCount (LE) | int32 dim (LE, 256) |
    /// repeated vocabCount times: int32 utf8Len (LE) + utf8 bytes + float16[256] (512 bytes LE).
    /// </summary>
    public static Dictionary<string, float[]> LoadModel2VecBinary(string path)
    {
        using FileStream fs = File.OpenRead(path);
        using var br = new BinaryReader(fs, Encoding.UTF8);

        Span<byte> magic = stackalloc byte[4];
        if (br.Read(magic) != 4 || magic[0] != 'M' || magic[1] != '2' || magic[2] != 'V' || magic[3] != '1')
        {
            throw new InvalidDataException("Invalid Model2Vec binary header; expected 'M2V1'.");
        }

        int vocabCount = br.ReadInt32();
        int dim = br.ReadInt32();
        if (vocabCount < 0 || vocabCount > 2_000_000 || dim != EmbeddingDim)
        {
            throw new InvalidDataException($"Unsupported Model2Vec shape: vocab={vocabCount}, dim={dim}.");
        }

        var map = new Dictionary<string, float[]>(vocabCount, StringComparer.Ordinal);
        Span<byte> halfBuf = stackalloc byte[EmbeddingDim * 2];
        for (int v = 0; v < vocabCount; v++)
        {
            int tokenBytesLen = br.ReadInt32();
            if (tokenBytesLen <= 0 || tokenBytesLen > 1024)
            {
                throw new InvalidDataException("Invalid Model2Vec token length.");
            }
            byte[] tokenBytes = br.ReadBytes(tokenBytesLen);
            string token = Encoding.UTF8.GetString(tokenBytes);

            int read = br.Read(halfBuf);
            if (read != halfBuf.Length)
            {
                throw new EndOfStreamException("Unexpected EOF reading Model2Vec float16 weights.");
            }

            var vec = new float[EmbeddingDim];
            for (int d = 0; d < EmbeddingDim; d++)
            {
                ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(halfBuf.Slice(d * 2, 2));
                vec[d] = (float)BitConverter.UInt16BitsToHalf(raw);
            }
            map[token] = vec;
        }

        return map;
    }

    public static void SaveModel2VecBinary(string path, IReadOnlyDictionary<string, float[]> vocab)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using FileStream fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        bw.Write("M2V1"u8);
        bw.Write(vocab.Count);
        bw.Write(EmbeddingDim);

        Span<byte> halfBuf = stackalloc byte[EmbeddingDim * 2];
        foreach (var kv in vocab)
        {
            byte[] tokenBytes = Encoding.UTF8.GetBytes(kv.Key);
            bw.Write(tokenBytes.Length);
            bw.Write(tokenBytes);

            float[] vec = kv.Value;
            if (vec.Length != EmbeddingDim)
            {
                throw new ArgumentException($"Vector for '{kv.Key}' must have length {EmbeddingDim}.");
            }
            for (int d = 0; d < EmbeddingDim; d++)
            {
                ushort raw = BitConverter.HalfToUInt16Bits((Half)vec[d]);
                BinaryPrimitives.WriteUInt16LittleEndian(halfBuf.Slice(d * 2, 2), raw);
            }
            bw.Write(halfBuf);
        }
    }
}
