using System.Collections.Immutable;

namespace CombatAssistant.Core;

// Domain model of the assistant. It knows nothing about Valheim or Unity: the game adapter fills
// these records once per input cycle and the planners decide on them.

/// <summary>Three-valued fact. <see cref="Unknown"/> is never treated as safe.</summary>
public enum Knowledge { Unknown, No, Yes }

/// <summary>Whether a potion can be drunk right now according to vanilla cooldown rules.</summary>
public enum Readiness { Unknown, Blocked, Ready }

public enum ResourceKind { Health, Stamina }

public enum ActionKind { None, Dodge, HealthPotion, StaminaPotion }

/// <summary>Dodge direction relative to the player.</summary>
public enum Direction { Left, Right, Back, Forward }

/// <summary>How much of the missing resource is already being restored by active effects.</summary>
public enum Recovery { Unknown, None, Sufficient, Insufficient }

/// <summary>What the game returned when an action was requested.</summary>
public enum Receipt { NotSubmitted, Submitted, Rejected, Unknown }

/// <summary>Life cycle of the single action the assistant may have in flight (see <see cref="ActionLedger"/>).</summary>
public enum TransactionState { Idle, Planned, Submitted, Confirmed, Rejected, Unknown, Settling }

/// <summary>
/// Change counters of the parts of the game state a decision depends on.
/// A decision is only executed if the counters are unchanged at commit time.
/// </summary>
public readonly record struct Revision(long Player, long Inventory, long Effects, long Input);

/// <summary>A health or stamina reading.</summary>
public readonly record struct Resource(double Current, double Maximum, bool Known = true)
{
    /// <summary>True when the values are known, finite and consistent.</summary>
    public bool Valid => Known
        && double.IsFinite(Current) && double.IsFinite(Maximum)
        && Current >= 0 && Maximum > 0 && Current <= Maximum;

    /// <summary>True when the current/maximum ratio is at or below <paramref name="threshold"/> (0..1, inclusive).</summary>
    public bool Below(double threshold) => Valid
        && double.IsFinite(threshold) && threshold >= 0 && threshold <= 1
        && Current / Maximum <= threshold;
}

/// <summary>User settings, as the planners see them. Invalid values disable the feature they belong to.</summary>
public sealed record Settings
{
    public bool Enabled { get; init; } = true;

    /// <summary>Test mode: decisions are computed and shown, but no action is ever sent to the game.</summary>
    public bool DryRun { get; init; } = true;

    public bool AutoDodgeEnabled { get; init; } = true;
    public bool AutoPotionEnabled { get; init; } = true;

    /// <summary>Drink a health potion at or below this health ratio.</summary>
    public double HealthThreshold { get; init; } = .30;

    /// <summary>Drink a stamina potion at or below this stamina ratio (only in or right after combat).</summary>
    public double StaminaThreshold { get; init; } = .25;

    /// <summary>Seconds after the last threat during which stamina potions are still allowed.</summary>
    public double CombatGrace { get; init; } = 3;

    /// <summary>Minimum measured hit rate of an enemy attack before it is dodged.</summary>
    public double MinConfidence { get; init; } = .85;

    /// <summary>Seconds without confirmation after which a sent request becomes <see cref="TransactionState.Unknown"/>.</summary>
    public double ConfirmationTimeout { get; init; } = 1.5;

    /// <summary>Seconds to wait after a rejected request.</summary>
    public double RejectedBackoff { get; init; } = .5;

    /// <summary>Seconds to wait after a confirmed action before planning the next one.</summary>
    public double Separation { get; init; } = .15;

    public bool PotionValid => IsRatio(HealthThreshold) && IsRatio(StaminaThreshold) && IsPositive(CombatGrace);
    public bool DodgeValid => IsRatio(MinConfidence);
    public bool CommonValid => IsPositive(ConfirmationTimeout) && IsPositive(RejectedBackoff) && IsPositive(Separation);

    private static bool IsRatio(double value) => double.IsFinite(value) && value >= 0 && value <= 1;
    private static bool IsPositive(double value) => double.IsFinite(value) && value > 0;
}

/// <summary>
/// A potion the assistant may use, built at runtime from the game's item registry.
/// Every <c>...Verified</c> flag must be set by the adapter: definitions are data, never a guess.
/// </summary>
/// <param name="Prefab">Canonical item prefab name, e.g. <c>MeadHealthMinor</c>.</param>
/// <param name="BuildKey">Game build the definition was read from.</param>
/// <param name="Evidence">Where the definition came from, for diagnostics.</param>
/// <param name="BlockingEffects">Active effects (by id or category) that make vanilla refuse this potion.</param>
/// <param name="BlocksPotions">Potions this one blocks once drunk.</param>
/// <param name="UsefulRecovery">Amount restored, when known; used to rank candidates.</param>
/// <param name="RecoveryDelay">Seconds before the recovery starts, when known; used to rank candidates.</param>
public sealed record PotionDefinition(
    string Prefab,
    ResourceKind Kind,
    string BuildKey,
    string Evidence,
    bool Verified,
    bool EligibilityVerified,
    bool BlocksVerified,
    bool RecoveryVerified,
    ImmutableArray<string> BlockingEffects,
    ImmutableArray<string> BlocksPotions,
    double? UsefulRecovery = null,
    double? RecoveryDelay = null)
{
    /// <summary>True when every flag is verified, the data is complete and it belongs to <paramref name="build"/>.</summary>
    public bool Valid(string build) =>
        Verified && EligibilityVerified && BlocksVerified && RecoveryVerified
        && !string.IsNullOrWhiteSpace(Evidence)
        && !string.IsNullOrWhiteSpace(Prefab)
        && !string.IsNullOrWhiteSpace(BuildKey) && BuildKey == build
        && Enum.IsDefined(Kind)
        && !BlockingEffects.IsDefault && !BlocksPotions.IsDefault
        && BlockingEffects.All(id => !string.IsNullOrWhiteSpace(id))
        && BlocksPotions.All(id => !string.IsNullOrWhiteSpace(id))
        && (UsefulRecovery is null || (double.IsFinite(UsefulRecovery.Value) && UsefulRecovery > 0))
        && (RecoveryDelay is null || (double.IsFinite(RecoveryDelay.Value) && RecoveryDelay >= 0));
}

/// <summary>An item in hotbar slot 1..8.</summary>
/// <param name="Identity">Stable id of this exact stack, to detect a swap between decision and commit.</param>
/// <param name="CanConsume">Whether vanilla would accept it right now.</param>
public sealed record HotbarItem(int Slot, string Identity, string Prefab, int Quantity, Knowledge CanConsume);

/// <summary>A possible dodge direction.</summary>
/// <param name="PathSafe">Whether the whole dodge path is free (walls, drops, water).</param>
/// <param name="Risk">Lower is better, e.g. closeness to other enemies at the end of the dodge.</param>
/// <param name="ManualAlignment">How much it agrees with the direction the player is moving; used as a tie-breaker.</param>
public sealed record DirectionCandidate(Direction Direction, Knowledge PathSafe, double Risk, double ManualAlignment);

/// <summary>Uniquely identifies one hit of one enemy attack, so the same hit is never handled twice.</summary>
public readonly record struct ThreatKey(long Epoch, string SourceId, int Generation, long AttackSequence, int HitIndex);

/// <summary>An incoming hit.</summary>
/// <param name="Early">Earliest time (simulation seconds) the hit can land.</param>
/// <param name="Late">Latest time the hit can land.</param>
/// <param name="Confidence">Measured probability that this attack actually hits (0..1).</param>
/// <param name="Verified">Whether the timing comes from a complete calibration.</param>
/// <param name="Pve">True for hits from creatures, never from other players.</param>
/// <param name="Dodgeable">Whether vanilla lets dodge invincibility ignore this hit.</param>
public sealed record Threat(ThreatKey Key, double Early, double Late, double Confidence, bool Verified, bool Pve, bool Dodgeable);

/// <summary>Measured timing of the player's own dodge.</summary>
/// <param name="LatencyMin">Shortest delay from request to invincibility.</param>
/// <param name="LatencyMax">Longest delay from request to invincibility.</param>
/// <param name="IStart">Invincibility start, relative to the dodge start.</param>
/// <param name="IEnd">Invincibility end, relative to the dodge start.</param>
/// <param name="Margin">Safety margin added on both sides.</param>
public sealed record Timing(double LatencyMin, double LatencyMax, double IStart, double IEnd, double Margin, bool Verified)
{
    public bool Valid => Verified
        && new[] { LatencyMin, LatencyMax, IStart, IEnd, Margin }.All(double.IsFinite)
        && LatencyMin >= 0 && LatencyMax >= LatencyMin
        && IStart >= 0 && IEnd >= IStart
        && Margin >= 0;
}

/// <summary>
/// Everything the planners need, captured once per input cycle on the game's main thread.
/// Immutable: the same snapshot always gives the same decision.
/// </summary>
public sealed record WorldSnapshot
{
    /// <summary>Increases on scene change, death, teleport or player change; older data is then ignored.</summary>
    public long Epoch { get; init; }

    /// <summary>One per input opportunity; a cycle can produce at most one action.</summary>
    public long Cycle { get; init; }

    /// <summary>Game time in seconds (may restart with the scene).</summary>
    public double SimTime { get; init; }

    /// <summary>Real time in seconds, never going backwards.</summary>
    public double MonotonicTime { get; init; }

    public string BuildKey { get; init; } = "";
    public Revision Revision { get; init; }

    /// <summary>The snapshot belongs to the player controlled on this PC.</summary>
    public Knowledge LocalControlled { get; init; }

    /// <summary>The game accepts input (no menu, chat, inventory, map, ...).</summary>
    public Knowledge ContextAllowed { get; init; }

    /// <summary>The player is acting manually right now; the assistant then stays out of the way.</summary>
    public Knowledge ManualOverride { get; init; }

    /// <summary>All vanilla conditions for starting a dodge hold, stamina included.</summary>
    public Knowledge CanDodge { get; init; }

    /// <summary>Drinking now would not get in the way of a dodge.</summary>
    public Knowledge PotionWindowSafe { get; init; }

    public bool PotionCapability { get; init; }
    public bool DodgeCapability { get; init; }

    /// <summary>False when some threats may be missing (queue overflow, unknown data); no new action is then planned.</summary>
    public bool CoverageComplete { get; init; }

    public bool EffectsKnown { get; init; }
    public bool InVerifiedCombat { get; init; }
    public double? LastVerifiedThreatTime { get; init; }
    public Resource Health { get; init; }
    public Resource Stamina { get; init; }
    public Recovery HealthRecovery { get; init; }
    public Recovery StaminaRecovery { get; init; }
    public ImmutableArray<HotbarItem> Hotbar { get; init; } = ImmutableArray<HotbarItem>.Empty;
    public ImmutableHashSet<string> ActiveEffects { get; init; } = ImmutableHashSet<string>.Empty;
    public ImmutableArray<PotionDefinition> Catalog { get; init; } = ImmutableArray<PotionDefinition>.Empty;
    public ImmutableArray<Threat> Threats { get; init; } = ImmutableArray<Threat>.Empty;
    public ImmutableArray<DirectionCandidate> Directions { get; init; } = ImmutableArray<DirectionCandidate>.Empty;
    public Timing? Timing { get; init; }

    /// <summary>True when the assistant may act at all in this snapshot.</summary>
    public bool Allowed => SnapshotGuard.HeaderValid(this)
        && LocalControlled == Knowledge.Yes
        && ContextAllowed == Knowledge.Yes
        && ManualOverride == Knowledge.No
        && double.IsFinite(SimTime) && double.IsFinite(MonotonicTime)
        && SimTime >= 0 && MonotonicTime >= 0
        && Epoch >= 0 && Cycle >= 0;
}

/// <summary>What the planners decided for one snapshot.</summary>
/// <param name="Reason">Short machine-readable reason, shown in the panel and the log.</param>
/// <param name="Target">Best time to act (simulation seconds).</param>
/// <param name="Deadline">Latest time the action still makes sense.</param>
public sealed record Decision(
    ActionKind Kind,
    string Reason,
    long Epoch,
    long Cycle,
    Revision Revision,
    double Target,
    double Deadline,
    HotbarItem? Item = null,
    PotionDefinition? Potion = null,
    Direction? Direction = null,
    ThreatKey? Threat = null)
{
    public bool IsNone => Kind == ActionKind.None;

    /// <summary>A "do nothing" decision for <paramref name="snapshot"/>.</summary>
    public static Decision None(WorldSnapshot snapshot, string reason) => new(
        ActionKind.None, reason, snapshot.Epoch, snapshot.Cycle, snapshot.Revision, snapshot.SimTime, snapshot.SimTime);
}

/// <summary>Unique id of a request: the epoch it belongs to plus a sequence number.</summary>
public readonly record struct RequestId(long Epoch, long Sequence);

public sealed record DodgeRequest(RequestId Id, Direction Direction, double Deadline);

public sealed record PotionRequest(RequestId Id, int Slot, string ItemIdentity, string Prefab, double Deadline);

/// <summary>
/// The only way the assistant acts on the game. The adapter implements it with the same entry points
/// vanilla uses for keyboard input, so the game applies all its normal rules.
/// </summary>
public interface IVanillaActionGateway
{
    Receipt RequestDodge(DodgeRequest request);

    Receipt RequestHotbarPotion(PotionRequest request);

    /// <summary>Undo any input the assistant added. The Valheim adapter injects none, so it does nothing there.</summary>
    void ReleaseSyntheticContribution();
}
