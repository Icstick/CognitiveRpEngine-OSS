using System.Collections.Immutable;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Companion;

public sealed record UserMessageOutcome(
    double AbsenceHours,
    bool AbsenceTriggered,
    IReadOnlyList<AppliedEventRecord> Events,
    StateVector6D ProjectedState);

public sealed class CompanionHomeostasisEngine
{
    public const double MicroStepSeconds = 300.0;
    public const double AcuteWindowSeconds = 900.0;

    private readonly IClockProvider? _clock;
    private readonly ICepackAssetStore? _assetStore;
    private readonly Dictionary<string, List<double>> _eventHistory = new(StringComparer.Ordinal);
    private readonly List<AppliedEventRecord> _lastEventsSummary = new(5);

    private CompanionHomeostasisProfile _profile;
    private StateVector6D _alignedState;
    private double _alignedAnchorWallTs;
    private double _pendingUnalignedSeconds;
    private double _lastCommittedWallTs;

    private static readonly Regex ChatFeedingRegex = new(
        @"(?:给你带了|留了(?:一半|些|点)?给你|请你吃|投喂|吃点心|吃晚饭|吃午饭|吃早饭|热汤面|果点|小蛋糕|点心|奶茶|热馄饨|火锅|拉面)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ChatCoffeeRegex = new(
        @"(?:喝(?:杯|点)?咖啡|请你喝咖啡|美式|拿铁|意式浓缩|手冲咖啡)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ChatTeaRegex = new(
        @"(?:泡(?:了)?(?:一)?壶茶|喝(?:点|杯)?茶|花茶|红茶|绿茶|乌龙茶|普洱|铁观音|热茶)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private BodyPhysiologySnapshot? _bodySnapshot;
    private double _bodyTs;
    private LifestyleSnapshot? _lifestyleSnapshot;
    private double _lifestyleTs;
    private double _caffeineIntakeMg;
    private double _caffeineIntakeWallTs;
    private double _circadianShiftHours;
    private double _circadianShiftUpdatedTs;
    private double _lastMealWallTs;
    private string _lowGlucoseDate = string.Empty;
    private int _lowGlucoseTriggerCount;
    private double _lastLowGlucoseWallTs;
    private bool _builtInLifeSleeping;
    private bool _builtInLifeQuiet;

    public CompanionHomeostasisEngine(
        IClockProvider? clock = null,
        ICepackAssetStore? assetStore = null,
        string characterId = "",
        TimeZoneInfo? timeZone = null,
        int sleepStartHour = 23,
        int sleepEndHour = 7,
        double absenceThresholdHours = 18.0,
        double repeatWindowSeconds = 7200.0,
        double maxSingleDelta = 15.0,
        double snapshotTtlSeconds = BorbelyPhysiologyModel.DefaultSnapshotTtlSeconds,
        bool bodyFusionEnabled = true,
        bool lifestyleFusionEnabled = true,
        bool enableAbsencePrompt = true,
        bool useAutonomousCircadianFallback = false)
    {
        _clock = clock;
        _assetStore = assetStore;
        CharacterId = characterId;
        TimeZone = timeZone ?? clock?.LocalTimeZone ?? ResolveDefaultTimeZone();
        SleepStartHour = sleepStartHour;
        SleepEndHour = sleepEndHour;
        AbsenceThresholdHours = absenceThresholdHours;
        RepeatWindowSeconds = Math.Max(60.0, repeatWindowSeconds);
        MaxSingleDelta = Math.Max(1.0, maxSingleDelta);
        SnapshotTtlSeconds = Math.Max(60.0, snapshotTtlSeconds);
        BodyFusionEnabled = bodyFusionEnabled;
        LifestyleFusionEnabled = lifestyleFusionEnabled;
        EnableAbsencePrompt = enableAbsencePrompt;
        UseAutonomousCircadianFallback = useAutonomousCircadianFallback;

        var catalog = !string.IsNullOrWhiteSpace(characterId) ? _assetStore?.GetCatalog(characterId) : null;
        _profile = CompanionHomeostasisProfile.FromCatalog(catalog);
        _alignedState = StateVector6D.FromProfile(_profile);
    }

    public string CharacterId { get; private set; }
    public CompanionHomeostasisProfile Profile => _profile;
    public TimeZoneInfo TimeZone { get; set; }
    public int SleepStartHour { get; set; }
    public int SleepEndHour { get; set; }
    public double AbsenceThresholdHours { get; set; }
    public double RepeatWindowSeconds { get; set; }
    public double MaxSingleDelta { get; set; }
    public double SnapshotTtlSeconds { get; set; }
    public bool BodyFusionEnabled { get; set; }
    public bool LifestyleFusionEnabled { get; set; }
    public bool EnableAbsencePrompt { get; set; }
    public bool UseAutonomousCircadianFallback { get; set; }
    public double LowGlucoseThreshold { get; set; } = 3.85;
    public int MaxDailyLowGlucoseTriggers { get; set; } = 2;
    public double LastMealWallTs => _lastMealWallTs;
    public int LowGlucoseTriggerCountToday => _lowGlucoseTriggerCount;

    public StateVector6D AlignedAnchorState => _alignedState;
    public double AlignedAnchorWallTs => _alignedAnchorWallTs;
    public double PendingUnalignedSeconds => _pendingUnalignedSeconds;
    public double LastTickTs => _lastCommittedWallTs;

    public double LastUserMsgTs { get; set; }
    public double LastBotSendTs { get; set; }
    public double AbsenceCreditedHours { get; private set; }
    public double PendingAbsenceHours { get; private set; }
    public double PendingAbsenceExpiresAt { get; private set; }

    public string LastEventName { get; private set; } = string.Empty;
    public double LastEventTs { get; private set; }
    public bool LastEventIsGroup { get; private set; }
    public IReadOnlyList<AppliedEventRecord> LastEventsSummary => _lastEventsSummary;

    public void ReloadCatalogProfile(string characterId)
    {
        CharacterId = characterId;
        var catalog = !string.IsNullOrWhiteSpace(characterId) ? _assetStore?.GetCatalog(characterId) : null;
        _profile = CompanionHomeostasisProfile.FromCatalog(catalog);
    }

    public void ResetToBaseline(double? now = null)
    {
        double ts = ResolveNow(now);
        _alignedState = StateVector6D.FromProfile(_profile);
        _alignedAnchorWallTs = ts;
        _pendingUnalignedSeconds = 0.0;
        _lastCommittedWallTs = ts;
        AbsenceCreditedHours = 0.0;
        PendingAbsenceHours = 0.0;
        PendingAbsenceExpiresAt = 0.0;
        _eventHistory.Clear();
        LastEventName = string.Empty;
        LastEventTs = 0.0;
        LastEventIsGroup = false;
        _lastEventsSummary.Clear();
    }

    public void RestoreAnchor(
        StateVector6D alignedState,
        double alignedAnchorWallTs,
        double pendingUnalignedSeconds)
    {
        _alignedState = ClampState(alignedState, _profile);
        _alignedAnchorWallTs = alignedAnchorWallTs;
        _pendingUnalignedSeconds = Math.Clamp(pendingUnalignedSeconds, 0.0, MicroStepSeconds - 1e-9);
        _lastCommittedWallTs = alignedAnchorWallTs + _pendingUnalignedSeconds;
    }

    public CompanionHomeostasisEngine CreateIsolatedSessionEngine(string? characterId = null) =>
        new(
            clock: _clock,
            assetStore: _assetStore,
            characterId: string.IsNullOrWhiteSpace(characterId) ? CharacterId : characterId,
            timeZone: TimeZone,
            sleepStartHour: SleepStartHour,
            sleepEndHour: SleepEndHour,
            absenceThresholdHours: AbsenceThresholdHours,
            repeatWindowSeconds: RepeatWindowSeconds,
            maxSingleDelta: MaxSingleDelta,
            snapshotTtlSeconds: SnapshotTtlSeconds,
            bodyFusionEnabled: BodyFusionEnabled,
            lifestyleFusionEnabled: LifestyleFusionEnabled,
            enableAbsencePrompt: EnableAbsencePrompt,
            useAutonomousCircadianFallback: UseAutonomousCircadianFallback)
        {
            LowGlucoseThreshold = LowGlucoseThreshold,
            MaxDailyLowGlucoseTriggers = MaxDailyLowGlucoseTriggers
        };

    public CompanionHomeostasisEngine CloneForReadOnlyProjection()
    {
        var clone = new CompanionHomeostasisEngine(
            clock: _clock,
            assetStore: _assetStore,
            characterId: CharacterId,
            timeZone: TimeZone,
            sleepStartHour: SleepStartHour,
            sleepEndHour: SleepEndHour,
            absenceThresholdHours: AbsenceThresholdHours,
            repeatWindowSeconds: RepeatWindowSeconds,
            maxSingleDelta: MaxSingleDelta,
            snapshotTtlSeconds: SnapshotTtlSeconds,
            bodyFusionEnabled: BodyFusionEnabled,
            lifestyleFusionEnabled: LifestyleFusionEnabled,
            enableAbsencePrompt: EnableAbsencePrompt,
            useAutonomousCircadianFallback: UseAutonomousCircadianFallback)
        {
            LowGlucoseThreshold = LowGlucoseThreshold,
            MaxDailyLowGlucoseTriggers = MaxDailyLowGlucoseTriggers
        };

        clone._profile = _profile;
        clone._alignedState = _alignedState;
        clone._alignedAnchorWallTs = _alignedAnchorWallTs;
        clone._pendingUnalignedSeconds = _pendingUnalignedSeconds;
        clone._lastCommittedWallTs = _lastCommittedWallTs;
        clone.LastUserMsgTs = LastUserMsgTs;
        clone.LastBotSendTs = LastBotSendTs;
        clone.AbsenceCreditedHours = AbsenceCreditedHours;
        clone.PendingAbsenceHours = PendingAbsenceHours;
        clone.PendingAbsenceExpiresAt = PendingAbsenceExpiresAt;
        clone.LastEventName = LastEventName;
        clone.LastEventTs = LastEventTs;
        clone.LastEventIsGroup = LastEventIsGroup;
        clone._bodySnapshot = _bodySnapshot;
        clone._bodyTs = _bodyTs;
        clone._lifestyleSnapshot = _lifestyleSnapshot;
        clone._lifestyleTs = _lifestyleTs;
        clone._caffeineIntakeMg = _caffeineIntakeMg;
        clone._caffeineIntakeWallTs = _caffeineIntakeWallTs;
        clone._circadianShiftHours = _circadianShiftHours;
        clone._circadianShiftUpdatedTs = _circadianShiftUpdatedTs;
        clone._lastMealWallTs = _lastMealWallTs;
        clone._lowGlucoseDate = _lowGlucoseDate;
        clone._lowGlucoseTriggerCount = _lowGlucoseTriggerCount;
        clone._lastLowGlucoseWallTs = _lastLowGlucoseWallTs;
        clone._builtInLifeSleeping = _builtInLifeSleeping;
        clone._builtInLifeQuiet = _builtInLifeQuiet;
        clone.LowGlucoseThreshold = LowGlucoseThreshold;
        clone.MaxDailyLowGlucoseTriggers = MaxDailyLowGlucoseTriggers;

        foreach (var (k, v) in _eventHistory)
        {
            clone._eventHistory[k] = new List<double>(v);
        }

        return clone;
    }

    /// <summary>
    /// Computes active hours between two Unix timestamps after subtracting the daily sleep window
    /// (default 23:00–07:00 in local timezone).
    /// </summary>
    public static double ActiveHoursBetween(
        double tStart,
        double tEnd,
        int sleepStartHour = 23,
        int sleepEndHour = 7,
        TimeZoneInfo? tz = null)
    {
        if (tStart <= 0.0 || tEnd <= tStart)
        {
            return 0.0;
        }

        var zone = tz ?? ResolveDefaultTimeZone();
        double totalSeconds = tEnd - tStart;
        int sh = ((sleepStartHour % 24) + 24) % 24;
        int eh = ((sleepEndHour % 24) + 24) % 24;
        if (sh == eh)
        {
            return totalSeconds / 3600.0;
        }

        var dtStart = BorbelyPhysiologyModel.ToLocalDateTimeOffset(tStart, zone);
        var dtEnd = BorbelyPhysiologyModel.ToLocalDateTimeOffset(tEnd, zone);

        double sleepSeconds = 0.0;
        var curDay = dtStart.Date.AddDays(-1);
        var endDay = dtEnd.Date.AddDays(1);

        while (curDay <= endDay)
        {
            DateTimeOffset winStart;
            DateTimeOffset winEnd;

            var startLocal = new DateTime(curDay.Year, curDay.Month, curDay.Day, sh, 0, 0, DateTimeKind.Unspecified);
            var endDate = sh > eh ? curDay.AddDays(1) : curDay;
            var endLocal = new DateTime(endDate.Year, endDate.Month, endDate.Day, eh, 0, 0, DateTimeKind.Unspecified);

            winStart = new DateTimeOffset(startLocal, zone.GetUtcOffset(startLocal));
            winEnd = new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal));

            var overlapStart = dtStart > winStart ? dtStart : winStart;
            var overlapEnd = dtEnd < winEnd ? dtEnd : winEnd;
            if (overlapEnd > overlapStart)
            {
                sleepSeconds += (overlapEnd - overlapStart).TotalSeconds;
            }

            curDay = curDay.AddDays(1);
        }

        return Math.Max(0.0, (totalSeconds - sleepSeconds) / 3600.0);
    }

    public double ActiveAbsenceHours(double? now = null)
    {
        double ts = ResolveNow(now);
        if (LastUserMsgTs <= 0.0)
        {
            return 0.0;
        }

        return ActiveHoursBetween(LastUserMsgTs, ts, SleepStartHour, SleepEndHour, TimeZone);
    }

    /// <summary>
    /// Pure read-only projection for 60s heartbeats and queries; never mutates committed anchor state.
    /// </summary>
    public StateVector6D ProjectStateReadOnly(double? now = null)
    {
        double ts = ResolveNow(now);
        if (_lastCommittedWallTs <= 0.0)
        {
            return _alignedState;
        }

        double total = ts > _lastCommittedWallTs
            ? Math.Max(_pendingUnalignedSeconds, ts - _alignedAnchorWallTs)
            : _pendingUnalignedSeconds;

        var projected = _alignedState;
        double stepTs = _alignedAnchorWallTs;
        double credited = AbsenceCreditedHours;

        long fullSteps = (long)Math.Floor((total + 1e-9) / MicroStepSeconds);
        for (long i = 0; i < fullSteps; i++)
        {
            stepTs += MicroStepSeconds;
            projected = ExecuteMicroStep(projected, MicroStepSeconds, stepTs, ref credited);
        }

        double remainder = Math.Max(0.0, total - fullSteps * MicroStepSeconds);
        if (remainder > 1e-9)
        {
            projected = ExecuteMicroStep(projected, remainder, stepTs + remainder, ref credited);
        }

        return projected;
    }

    /// <summary>
    /// Deterministic 300s micro-step semigroup advancement.
    /// Accumulates sub-300s intervals directly in 0-relative PendingUnalignedSeconds (avoiding Unix-epoch
    /// mantissa precision drift) and executes exact 300s steps at full double precision.
    /// </summary>
    public void AdvanceClock(double dtSeconds)
    {
        if (dtSeconds <= 0.0)
        {
            return;
        }

        if (_lastCommittedWallTs <= 0.0)
        {
            _alignedAnchorWallTs = ResolveNow(null);
            _lastCommittedWallTs = _alignedAnchorWallTs;
            _pendingUnalignedSeconds = 0.0;
        }

        _pendingUnalignedSeconds += dtSeconds;
        long fullSteps = (long)Math.Floor((_pendingUnalignedSeconds + 1e-9) / MicroStepSeconds);
        if (fullSteps > 0)
        {
            double credited = AbsenceCreditedHours;
            for (long i = 0; i < fullSteps; i++)
            {
                _alignedAnchorWallTs += MicroStepSeconds;
                _alignedState = ExecuteMicroStep(_alignedState, MicroStepSeconds, _alignedAnchorWallTs, ref credited);
            }

            AbsenceCreditedHours = credited;
            _pendingUnalignedSeconds = Math.Max(0.0, _pendingUnalignedSeconds - fullSteps * MicroStepSeconds);
        }

        _lastCommittedWallTs = _alignedAnchorWallTs + _pendingUnalignedSeconds;
        PruneExpiredState(_lastCommittedWallTs);
    }

    public void Tick(double? now = null)
    {
        double ts = ResolveNow(now);
        if (_lastCommittedWallTs <= 0.0)
        {
            _alignedAnchorWallTs = ts;
            _lastCommittedWallTs = ts;
            _pendingUnalignedSeconds = 0.0;
        }
        else if (ts > _lastCommittedWallTs)
        {
            double total = Math.Max(_pendingUnalignedSeconds, ts - _alignedAnchorWallTs);
            long fullSteps = (long)Math.Floor((total + 1e-9) / MicroStepSeconds);
            if (fullSteps > 0)
            {
                double credited = AbsenceCreditedHours;
                for (long i = 0; i < fullSteps; i++)
                {
                    _alignedAnchorWallTs += MicroStepSeconds;
                    _alignedState = ExecuteMicroStep(_alignedState, MicroStepSeconds, _alignedAnchorWallTs, ref credited);
                }
                AbsenceCreditedHours = credited;
            }

            _pendingUnalignedSeconds = Math.Max(0.0, total - fullSteps * MicroStepSeconds);
            _lastCommittedWallTs = ts;
        }

        PruneExpiredState(ts);
    }

    private void PruneExpiredState(double ts)
    {
        // Prune expired repeat-decay history.
        double cutoff = ts - RepeatWindowSeconds;
        foreach (var key in _eventHistory.Keys.ToArray())
        {
            var kept = _eventHistory[key].Where(t => t > cutoff).ToList();
            if (kept.Count > 0)
            {
                _eventHistory[key] = kept;
            }
            else
            {
                _eventHistory.Remove(key);
            }
        }

        if (PendingAbsenceExpiresAt > 0.0 && ts > PendingAbsenceExpiresAt)
        {
            PendingAbsenceHours = 0.0;
            PendingAbsenceExpiresAt = 0.0;
        }
    }

    public void UpdateBodySnapshot(BodyPhysiologySnapshot? snapshot, double? now = null)
    {
        if (snapshot is null || !snapshot.Ok)
        {
            return;
        }

        double ts = ResolveNow(now);
        bool firstOrLowGlucose = _bodyTs <= 0.0 || snapshot.Glucose is < 3.9;
        _bodySnapshot = snapshot;
        _bodyTs = ts;

        if (snapshot.Caffeine is double caf && caf > 0.0)
        {
            _caffeineIntakeMg = caf;
            _caffeineIntakeWallTs = ts;
        }
        if (snapshot.CircShiftHours is double shift && shift > _circadianShiftHours)
        {
            _circadianShiftHours = shift;
            _circadianShiftUpdatedTs = ts;
        }

        // Immediate responsive blend onto aligned state (bounded step, preserves floor/coupling invariants).
        _alignedState = ApplyBodyFusion(_alignedState, ts, firstOrLowGlucose ? 300.0 : 60.0);
    }

    public void UpdateLifestyleSnapshot(LifestyleSnapshot? snapshot, double? now = null)
    {
        if (snapshot is null)
        {
            return;
        }

        _lifestyleSnapshot = snapshot;
        _lifestyleTs = ResolveNow(now);
    }

    public void RecordCaffeineIntake(double mg, double? now = null)
    {
        if (mg <= 0.0)
        {
            return;
        }

        double ts = ResolveNow(now);
        // Add residual active caffeine to new dose.
        var auto = BorbelyPhysiologyModel.EvaluateCircadianState(
            ts, TimeZone, SleepStartHour, SleepEndHour, _caffeineIntakeMg, _caffeineIntakeWallTs, _circadianShiftHours);
        _caffeineIntakeMg = auto.CaffeineMg + mg;
        _caffeineIntakeWallTs = ts;
    }

    public void SetCircadianShiftHours(double shiftHours, double? now = null)
    {
        _circadianShiftHours = Math.Clamp(shiftHours, 0.0, 4.0);
        _circadianShiftUpdatedTs = ResolveNow(now);
    }

    public void RecordMealOrSnack(double? now = null)
    {
        double ts = ResolveNow(now);
        if (ts > _lastMealWallTs)
        {
            _lastMealWallTs = ts;
        }
    }

    public void SetBuiltInLifeFlags(bool sleeping, bool quiet)
    {
        _builtInLifeSleeping = sleeping;
        _builtInLifeQuiet = quiet;
    }

    /// <summary>
    /// Automatically shifts circadian phase when the Owner chats late at night (00:30–04:45 local time),
    /// producing natural morning_groggy the next morning (07:00–08:30) and decaying smoothly afterward.
    /// </summary>
    public bool RecordLateNightPrivateChat(double? now = null)
    {
        double ts = ResolveNow(now);
        var local = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, TimeZone);
        double localHour = local.Hour + (local.Minute / 60.0);
        if (localHour < 0.5 || localHour > 4.75)
        {
            return false;
        }

        double currentShift = GetEffectiveCircadianShift(ts);
        double targetShift = Math.Min(1.8, Math.Max(currentShift + 0.35, 0.55 + Math.Min(1.1, localHour * 0.30)));
        _circadianShiftHours = Math.Round(targetShift, 3);
        _circadianShiftUpdatedTs = ts;
        return true;
    }

    public double GetEffectiveCircadianShift(double? now = null)
    {
        if (_circadianShiftHours <= 0.0) return 0.0;
        double ts = ResolveNow(now);
        if (_circadianShiftUpdatedTs <= 0.0 || ts <= _circadianShiftUpdatedTs)
        {
            return _circadianShiftHours;
        }

        // Preserve shift overnight through the morning awakening window (~9h), then decay with 14h half-life
        double elapsedHours = (ts - _circadianShiftUpdatedTs) / 3600.0;
        if (elapsedHours <= 9.0)
        {
            return _circadianShiftHours;
        }
        double decayed = _circadianShiftHours * Math.Pow(0.5, (elapsedHours - 9.0) / 14.0);
        return decayed < 0.05 ? 0.0 : decayed;
    }

    public CompanionPhysiologyPersistedState ExportPhysiologyState(double? now = null)
    {
        double ts = ResolveNow(now);
        var flags = ExternalFlags(ts);
        return new CompanionPhysiologyPersistedState(
            CharacterId: string.IsNullOrWhiteSpace(CharacterId) ? "chihiro" : CharacterId,
            GlucoseMmol: flags.Glucose ?? 5.0,
            LastMealWallTs: _lastMealWallTs,
            CaffeineMg: flags.CaffeineMg,
            CaffeineWallTs: _caffeineIntakeWallTs > 0.0 ? _caffeineIntakeWallTs : ts,
            CircShiftHours: GetEffectiveCircadianShift(ts),
            CircShiftUpdatedTs: _circadianShiftUpdatedTs > 0.0 ? _circadianShiftUpdatedTs : ts,
            LowGlucoseDate: _lowGlucoseDate,
            LowGlucoseTriggerCount: _lowGlucoseTriggerCount,
            LastLowGlucoseWallTs: _lastLowGlucoseWallTs,
            UpdatedWallTs: ts);
    }

    public void RestorePhysiologyState(CompanionPhysiologyPersistedState state)
    {
        if (state is null) return;
        _lastMealWallTs = state.LastMealWallTs;
        _caffeineIntakeMg = state.CaffeineMg;
        _caffeineIntakeWallTs = state.CaffeineWallTs;
        _circadianShiftHours = state.CircShiftHours;
        _circadianShiftUpdatedTs = state.CircShiftUpdatedTs;
        _lowGlucoseDate = state.LowGlucoseDate ?? string.Empty;
        _lowGlucoseTriggerCount = Math.Max(0, state.LowGlucoseTriggerCount);
        _lastLowGlucoseWallTs = state.LastLowGlucoseWallTs;
    }

    public void RecordLowGlucoseEmissionIfTriggered(double? now = null)
    {
        double ts = ResolveNow(now);
        var flags = ExternalFlags(ts);
        if (!flags.LowGlucose || flags.BodyFresh)
        {
            return;
        }
        string today = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, TimeZone).ToString("yyyy-MM-dd");
        if (!string.Equals(_lowGlucoseDate, today, StringComparison.Ordinal))
        {
            _lowGlucoseDate = today;
            _lowGlucoseTriggerCount = 0;
        }
        // Count at most once per 2h fasting episode
        if (_lastLowGlucoseWallTs <= 0.0 || (ts - _lastLowGlucoseWallTs) >= 7200.0)
        {
            _lowGlucoseTriggerCount++;
            _lastLowGlucoseWallTs = ts;
        }
    }

    public PhysiologyFlags ExternalFlags(double? now = null)
    {
        double ts = ResolveNow(now);
        double? autoGlucose = BorbelyPhysiologyModel.EvaluateAutonomousGlucose(
            ts, TimeZone, _lastMealWallTs, SleepStartHour, SleepEndHour);
        string today = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, TimeZone).ToString("yyyy-MM-dd");
        int usedToday = string.Equals(_lowGlucoseDate, today, StringComparison.Ordinal) ? _lowGlucoseTriggerCount : 0;
        bool withinEpisode = _lastLowGlucoseWallTs > 0.0 && (ts - _lastLowGlucoseWallTs) < 1800.0;
        bool allowAutoLowGlucose = MaxDailyLowGlucoseTriggers > 0 && (usedToday < MaxDailyLowGlucoseTriggers || withinEpisode);

        return BorbelyPhysiologyModel.ComputeFlags(
            wallTs: ts,
            tz: TimeZone,
            bodySnapshot: _bodySnapshot,
            bodyTs: _bodyTs,
            lifestyleSnapshot: _lifestyleSnapshot,
            lifestyleTs: _lifestyleTs,
            snapshotTtlSeconds: SnapshotTtlSeconds,
            bodyFusionEnabled: BodyFusionEnabled,
            lifestyleFusionEnabled: LifestyleFusionEnabled,
            useAutonomousCircadianFallback: UseAutonomousCircadianFallback,
            sleepStartHour: SleepStartHour,
            sleepEndHour: SleepEndHour,
            caffeineIntakeMg: _caffeineIntakeMg,
            caffeineIntakeWallTs: _caffeineIntakeWallTs,
            circadianShiftHours: GetEffectiveCircadianShift(ts),
            autonomousGlucose: autoGlucose,
            lowGlucoseThreshold: LowGlucoseThreshold,
            allowAutonomousLowGlucose: allowAutoLowGlucose,
            builtInLifeSleeping: _builtInLifeSleeping,
            builtInLifeQuiet: _builtInLifeQuiet);
    }

    public AppliedEventRecord ApplyEvent(
        CompanionEventSpec spec,
        double? now = null,
        bool isGroup = false,
        bool isOwner = true)
    {
        double ts = ResolveNow(now);
        double cutoff = ts - RepeatWindowSeconds;
        var recentHits = _eventHistory.TryGetValue(spec.Name, out var list)
            ? list.Where(t => t > cutoff).ToList()
            : new List<double>();

        int repeatIndex = recentHits.Count;
        double factor = Math.Pow(0.5, repeatIndex);

        var raw = CompanionEventDetector.ScaledDeltas(spec, isGroup, isOwner);
        var appliedBuilder = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);

        // Apply event onto the aligned anchor state (and any projected remainder is preserved via Tick prior to events).
        var current = _alignedState;
        foreach (var (dim, rawDelta) in raw)
        {
            double delta = rawDelta * factor;
            if (dim == CompanionDimensions.Warmth && delta > 0.0 && current.Energy <= 35.0)
            {
                delta *= 0.35;
            }

            delta = Math.Clamp(delta, -MaxSingleDelta, MaxSingleDelta);
            if (Math.Abs(delta) < 1e-6)
            {
                continue;
            }

            double oldVal = current.Get(dim);
            double newVal = Math.Clamp(oldVal + delta, _profile.GetFloor(dim), 100.0);

            if (dim == CompanionDimensions.Warmth && delta > 0.0 && current.Energy <= 35.0)
            {
                newVal = Math.Min(newVal, Math.Max(oldVal, 62.0));
            }

            if (dim == CompanionDimensions.Barrier
                && delta > 0.0
                && current.Closeness >= 75.0
                && !CompanionEventDetector.HostileEvents.Contains(spec.Name))
            {
                newVal = Math.Min(newVal, Math.Max(oldVal, 45.0));
            }

            current = current.With(dim, newVal, _profile);
            appliedBuilder[dim] = current.Get(dim) - oldVal;
        }

        if (current.Closeness >= 75.0
            && current.Barrier > 45.0
            && !CompanionEventDetector.HostileEvents.Contains(spec.Name))
        {
            current = current.With(CompanionDimensions.Barrier, Math.Min(current.Barrier, 45.0), _profile);
        }

        _alignedState = current;

        recentHits.Add(ts);
        _eventHistory[spec.Name] = recentHits;
        LastEventName = spec.Name;
        LastEventTs = ts;
        LastEventIsGroup = isGroup;

        var record = new AppliedEventRecord(
            Timestamp: ts,
            Name: spec.Name,
            LabelZh: spec.LabelZh,
            IsGroup: isGroup,
            RepeatIndex: repeatIndex,
            Factor: factor,
            AppliedDeltas: appliedBuilder.ToImmutable());

        _lastEventsSummary.Add(record);
        if (_lastEventsSummary.Count > 5)
        {
            _lastEventsSummary.RemoveAt(0);
        }

        return record;
    }

    public UserMessageOutcome OnUserMessage(
        string text,
        double? now = null,
        bool isGroup = false,
        bool isOwner = true)
    {
        double ts = ResolveNow(now);
        Tick(ts);

        double absenceHours = ActiveAbsenceHours(ts);
        bool absenceTriggered = false;

        if (isOwner)
        {
            if (EnableAbsencePrompt && !isGroup && absenceHours > AbsenceThresholdHours)
            {
                PendingAbsenceHours = absenceHours;
                PendingAbsenceExpiresAt = ts + 600.0;
                absenceTriggered = true;
            }
            LastUserMsgTs = ts;
            AbsenceCreditedHours = 0.0;

            if (!isGroup)
            {
                RecordLateNightPrivateChat(ts);
            }
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            if (ChatFeedingRegex.IsMatch(text))
            {
                RecordMealOrSnack(ts);
            }
            if (ChatCoffeeRegex.IsMatch(text))
            {
                RecordCaffeineIntake(75.0, ts);
            }
            else if (ChatTeaRegex.IsMatch(text))
            {
                RecordCaffeineIntake(30.0, ts);
            }
        }

        var hits = CompanionEventDetector.DetectEvents(text, isGroup: isGroup);
        var records = new List<AppliedEventRecord>(hits.Count);

        // Apply lowest-priority hits first so the highest-priority hit (hits[0]) anchors LastEventName.
        for (int i = hits.Count - 1; i >= 0; i--)
        {
            records.Add(ApplyEvent(hits[i].Spec, now: ts, isGroup: isGroup, isOwner: isOwner));
        }
        records.Reverse();

        return new UserMessageOutcome(
            AbsenceHours: Math.Round(absenceHours, 2),
            AbsenceTriggered: absenceTriggered,
            Events: records,
            ProjectedState: ProjectStateReadOnly(ts));
    }

    public void ClearPendingAbsence()
    {
        PendingAbsenceHours = 0.0;
        PendingAbsenceExpiresAt = 0.0;
    }

    public void OnBotSent(double? now = null)
    {
        double ts = ResolveNow(now);
        LastBotSendTs = Math.Max(LastBotSendTs, ts);
    }

    private StateVector6D ExecuteMicroStep(
        StateVector6D state,
        double dt,
        double stepWallTs,
        ref double creditedHours)
    {
        // 1. Exponential decay toward baselines for all 6 dimensions (full double precision, no rounding).
        double c = DecayDim(state.Closeness, _profile.BaselineCloseness, _profile.HalfLifeClosenessSeconds, _profile.FloorCloseness, dt);
        double b = DecayDim(state.Barrier, _profile.BaselineBarrier, _profile.HalfLifeBarrierSeconds, _profile.FloorBarrier, dt);
        double w = DecayDim(state.Warmth, _profile.BaselineWarmth, _profile.HalfLifeWarmthSeconds, _profile.FloorWarmth, dt);
        double e = DecayDim(state.Energy, _profile.BaselineEnergy, _profile.HalfLifeEnergySeconds, _profile.FloorEnergy, dt);
        double l = DecayDim(state.Lingering, _profile.BaselineLingering, _profile.HalfLifeLingeringSeconds, _profile.FloorLingering, dt);
        double f = DecayDim(state.Fluster, _profile.BaselineFluster, _profile.HalfLifeFlusterSeconds, _profile.FloorFluster, dt);

        // 2. Cross-dimensional coupling.
        if (c >= 75.0 && b > 45.0)
        {
            double excess = b - 45.0;
            b = Math.Clamp(45.0 + excess * Math.Pow(0.5, dt / 1800.0), _profile.FloorBarrier, 100.0);
        }

        if (e <= 35.0 && w > 62.0)
        {
            double excess = w - 62.0;
            double pulled = 62.0 + excess * Math.Pow(0.5, dt / 1800.0);
            if (e <= 20.0)
            {
                pulled = Math.Min(pulled, 65.0);
            }
            w = Math.Clamp(pulled, _profile.FloorWarmth, 100.0);
        }

        var next = new StateVector6D(c, b, w, e, l, f);

        // 3. External body fusion (only while body snapshot is fresh at stepWallTs).
        next = ApplyBodyFusion(next, stepWallTs, dt);

        // 4. Idempotent active-absence lingering credit.
        if (LastUserMsgTs > 0.0 && stepWallTs > LastUserMsgTs)
        {
            double activeH = ActiveHoursBetween(LastUserMsgTs, stepWallTs, SleepStartHour, SleepEndHour, TimeZone);
            if (activeH > AbsenceThresholdHours)
            {
                double targetCredit = Math.Min(20.0, 4.0 + (activeH - AbsenceThresholdHours) * 0.5);
                double delta = Math.Max(0.0, targetCredit - creditedHours);
                if (delta > 0.0)
                {
                    next = next.With(CompanionDimensions.Lingering, next.Lingering + delta, _profile);
                    creditedHours = targetCredit;
                }
            }
        }

        return next;
    }

    private StateVector6D ApplyBodyFusion(StateVector6D state, double ts, double dt)
    {
        if (!BodyFusionEnabled || _bodySnapshot is null || !_bodySnapshot.Ok || _bodyTs <= 0.0)
        {
            return state;
        }

        if ((ts - _bodyTs) > SnapshotTtlSeconds)
        {
            return state;
        }

        double stepDt = dt > 0.0 ? Math.Max(1.0, dt) : 60.0;
        double blend = Math.Clamp(1.0 - Math.Pow(0.5, stepDt / 420.0), 0.02, 0.5);

        double e = state.Energy;
        double w = state.Warmth;

        bool lowGlucose = _bodySnapshot.Glucose is < 3.9;
        if (lowGlucose)
        {
            double targetEnergy = _bodySnapshot.Energy is double be
                ? Math.Min(Math.Clamp(be, 0.0, 100.0), 32.0)
                : 32.0;
            double blended = e + (targetEnergy - e) * Math.Max(blend, 0.65);
            e = Math.Clamp(Math.Min(Math.Min(e, blended), 35.0), _profile.FloorEnergy, 100.0);
        }
        else if (_bodySnapshot.Energy is double bodyEnergy)
        {
            double targetEnergy = Math.Clamp(bodyEnergy, 0.0, 100.0);
            e = Math.Clamp(e + (targetEnergy - e) * blend, _profile.FloorEnergy, 100.0);
        }

        double stress = _bodySnapshot.Stress ?? 0.0;
        double? valence = _bodySnapshot.MoodValence;
        if (stress >= 70.0 || valence is <= -30.0)
        {
            w = Math.Clamp(w + (44.0 - w) * (blend * 0.35), _profile.FloorWarmth, 100.0);
        }
        else if (valence is >= 30.0 && e > 35.0)
        {
            w = Math.Clamp(w + (70.0 - w) * (blend * 0.25), _profile.FloorWarmth, 100.0);
        }

        if (e <= 35.0 && w > 62.0)
        {
            w = Math.Clamp(Math.Min(w, 62.0 + (w - 62.0) * (1.0 - blend)), _profile.FloorWarmth, 100.0);
        }

        return state with { Energy = e, Warmth = w };
    }

    private static double DecayDim(double cur, double baseline, double halfLife, double floor, double dt)
    {
        double decayed = baseline + (cur - baseline) * Math.Pow(0.5, dt / halfLife);
        return Math.Clamp(decayed, floor, 100.0);
    }

    private static StateVector6D ClampState(StateVector6D s, CompanionHomeostasisProfile p) =>
        new(
            Math.Clamp(s.Closeness, p.FloorCloseness, 100.0),
            Math.Clamp(s.Barrier, p.FloorBarrier, 100.0),
            Math.Clamp(s.Warmth, p.FloorWarmth, 100.0),
            Math.Clamp(s.Energy, p.FloorEnergy, 100.0),
            Math.Clamp(s.Lingering, p.FloorLingering, 100.0),
            Math.Clamp(s.Fluster, p.FloorFluster, 100.0));

    private double ResolveNow(double? now) =>
        now ?? _clock?.CurrentWallUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static TimeZoneInfo ResolveDefaultTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        }
        catch (TimeZoneNotFoundException)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "China Standard Time", "China Standard Time");
            }
        }
    }
}
