using System.Collections.Immutable;

namespace CognitiveRp.Kernel.Abstractions.Storage;

public sealed record LifePlaceSpec(
    string Id,
    string Name,
    bool Outdoor,
    string Description);

public sealed record LifeRouteSpec(
    string Id,
    string Origin,
    string Destination,
    int Minutes,
    string Mode);

public sealed record LifeBookSpec(
    string Id,
    string Title,
    string Author,
    int ChapterCount,
    int InitialChapter = 0,
    int InitialReadCharacters = 0,
    int TotalCharacters = 0,
    string InitialStatus = "未读");

public sealed record CepackLifeCatalog(
    ImmutableArray<LifePlaceSpec> Places,
    ImmutableArray<LifeRouteSpec> Routes,
    ImmutableArray<LifeBookSpec> Books,
    string HomePlaceId = "home",
    string BedroomPlaceId = "bedroom",
    string KitchenPlaceId = "kitchen",
    string LibraryPlaceId = "library");

public sealed record LifeBookProgress(
    string BookId,
    string Title,
    string Author,
    int CurrentChapter,
    int ChapterCount,
    string Status,
    double UpdatedWallTs);

public sealed record LifeTransitState(
    string OriginPlaceId,
    string DestinationPlaceId,
    ImmutableArray<string> RoutePlaceIds,
    string Mode,
    double DepartedWallTs,
    double ArriveWallTs,
    int TotalMinutes);

public sealed record LifeScheduleSlot(
    string TimeRange,
    string PlaceId,
    string PlaceName,
    string ActivityKind,
    string ActivityText,
    string? BookId = null);

public sealed record CompanionLifeStateSnapshot(
    string CharacterId,
    string CurrentPlaceId,
    string CurrentPlaceName,
    string ActivityKind,
    string ActivityText,
    LifeTransitState? ActiveTransit,
    string? ActiveBookId,
    ImmutableArray<LifeBookProgress> Books,
    ImmutableArray<LifeScheduleSlot> TodaySchedule,
    string ScheduleDate,
    double LastEvaluatedWallTs,
    double? ForcedSleepUntilWallTs = null,
    double? ManualOverrideUntilWallTs = null,
    int LastMealSlotIndex = -1,
    string LastMealDate = "");

public sealed record CompanionPhysiologyPersistedState(
    string CharacterId,
    double GlucoseMmol,
    double LastMealWallTs,
    double CaffeineMg,
    double CaffeineWallTs,
    double CircShiftHours,
    double CircShiftUpdatedTs,
    string LowGlucoseDate,
    int LowGlucoseTriggerCount,
    double LastLowGlucoseWallTs,
    double UpdatedWallTs);

public interface ICompanionLifeStateStore
{
    CompanionLifeStateSnapshot? GetLifeState(string characterId);
    ValueTask SaveLifeStateAsync(CompanionLifeStateSnapshot state, CancellationToken ct = default);

    CompanionPhysiologyPersistedState? GetPhysiologyState(string characterId);
    ValueTask SavePhysiologyStateAsync(CompanionPhysiologyPersistedState state, CancellationToken ct = default);
}
