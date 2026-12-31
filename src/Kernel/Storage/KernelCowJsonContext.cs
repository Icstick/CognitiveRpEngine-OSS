using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Storage;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(CowRecordHeader))]
[JsonSerializable(typeof(SensoryEskRow))]
[JsonSerializable(typeof(SharedTotemRow))]
[JsonSerializable(typeof(IfThenScriptRow))]
[JsonSerializable(typeof(LifecycleFactRow))]
[JsonSerializable(typeof(ProspectiveLedgerRow))]
[JsonSerializable(typeof(StoryletReadinessRow))]
[JsonSerializable(typeof(DyadicBeliefFrameRow))]
[JsonSerializable(typeof(SceneSpatialFrameRow))]
[JsonSerializable(typeof(CharacterArcStateRow))]
[JsonSerializable(typeof(OffScreenClockRow))]
[JsonSerializable(typeof(TimelineNode))]
[JsonSerializable(typeof(TurnEnvelope))]
[JsonSerializable(typeof(ProactiveQueueSnapshot))]
[JsonSerializable(typeof(DpoPreferencePairRow))]
[JsonSerializable(typeof(ImmutableDictionary<string, float>))]
[JsonSerializable(typeof(Dictionary<string, float>))]
[JsonSerializable(typeof(DisclosureRecord))]
public sealed partial class KernelCowJsonContext : JsonSerializerContext
{
    public static string SerializeCowRecord(CowRecordHeader record) =>
        JsonSerializer.Serialize(record, Default.CowRecordHeader);

    public static CowRecordHeader DeserializeCowRecord(string json) =>
        JsonSerializer.Deserialize(json, Default.CowRecordHeader)
        ?? throw new InvalidDataException("Failed to deserialize polymorphic CowRecordHeader.");
}
