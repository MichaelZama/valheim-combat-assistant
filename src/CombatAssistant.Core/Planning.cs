namespace CombatAssistant.Core;

/// <summary>Vanilla potion cooldown rule: a potion is refused while one of its blocking effects is active.</summary>
public static class Cooldowns
{
    public static Readiness Get(PotionDefinition potion, WorldSnapshot snapshot)
    {
        bool effectsUsable = snapshot.EffectsKnown
            && snapshot.ActiveEffects is not null
            && !snapshot.ActiveEffects.Any(string.IsNullOrWhiteSpace);

        if (potion is null || !potion.Valid(snapshot.BuildKey) || !effectsUsable)
            return Readiness.Unknown;

        return potion.BlockingEffects.Any(snapshot.ActiveEffects!.Contains) ? Readiness.Blocked : Readiness.Ready;
    }
}

/// <summary>Decides whether, when and where to dodge.</summary>
public static class DodgePlanner
{
    public static Decision Plan(WorldSnapshot snapshot, Settings settings)
    {
        if (!SnapshotGuard.HeaderValid(snapshot))
            return Decision.None(snapshot ?? new(), "InvalidSnapshot");

        snapshot = SnapshotGuard.ForPlanning(snapshot);

        if (!settings.AutoDodgeEnabled || !settings.DodgeValid || !snapshot.DodgeCapability || snapshot.Timing is not { Valid: true } timing)
            return Decision.None(snapshot, "UnsupportedProfile");
        if (!snapshot.CoverageComplete)
            return Decision.None(snapshot, "CoverageIncomplete");
        if (snapshot.CanDodge != Knowledge.Yes)
            return Decision.None(snapshot, "VanillaStateBlocked");

        DirectionCandidate? direction = BestDirection(snapshot);
        if (direction is null)
            return Decision.None(snapshot, "NoSafeDirection");

        // Earliest threat first; ties are broken deterministically so the same snapshot always gives the same answer.
        var threatsInOrder = snapshot.Threats
            .OrderBy(threat => threat.Early)
            .ThenBy(threat => threat.Key.SourceId, StringComparer.Ordinal)
            .ThenBy(threat => threat.Key.AttackSequence)
            .ThenBy(threat => threat.Key.HitIndex);

        foreach (Threat threat in threatsInOrder)
        {
            if (!IsDodgeCandidate(threat, snapshot, settings))
                continue;

            // The dodge must be requested so that invincibility covers the whole hit window [Early, Late]
            // for every possible request latency:
            //   request + LatencyMin + IEnd   >= Late  + Margin  ->  request >= earliestRequest
            //   request + LatencyMax + IStart <= Early - Margin  ->  request <= latestRequest
            double earliestRequest = threat.Late - timing.LatencyMin - timing.IEnd + timing.Margin;
            double latestRequest = threat.Early - timing.LatencyMax - timing.IStart - timing.Margin;

            bool windowExists = double.IsFinite(earliestRequest) && double.IsFinite(latestRequest)
                && earliestRequest <= latestRequest
                && latestRequest >= snapshot.SimTime;
            if (!windowExists)
                continue;

            // Aim for the middle of the window, but never in the past.
            double target = Math.Max(snapshot.SimTime, earliestRequest / 2 + latestRequest / 2);
            return new Decision(ActionKind.Dodge, "DodgeFeasible", snapshot.Epoch, snapshot.Cycle, snapshot.Revision,
                target, latestRequest, Direction: direction.Direction, Threat: threat.Key);
        }

        return Decision.None(snapshot, "NoFeasibleThreat");
    }

    /// <summary>Safest direction: lowest risk, then closest to the player's own movement, then a fixed order.</summary>
    private static DirectionCandidate? BestDirection(WorldSnapshot snapshot) => snapshot.Directions
        .Where(candidate => candidate.PathSafe == Knowledge.Yes
            && Enum.IsDefined(candidate.Direction)
            && double.IsFinite(candidate.Risk) && candidate.Risk >= 0
            && double.IsFinite(candidate.ManualAlignment))
        .OrderBy(candidate => candidate.Risk)
        .ThenByDescending(candidate => candidate.ManualAlignment)
        .ThenBy(candidate => candidate.Direction)
        .FirstOrDefault();

    /// <summary>Only current, calibrated, dodgeable creature hits that are likely enough to land.</summary>
    private static bool IsDodgeCandidate(Threat threat, WorldSnapshot snapshot, Settings settings) =>
        threat.Key.Epoch == snapshot.Epoch
        && threat.Verified && threat.Pve && threat.Dodgeable
        && double.IsFinite(threat.Confidence) && threat.Confidence >= settings.MinConfidence && threat.Confidence <= 1
        && double.IsFinite(threat.Early) && double.IsFinite(threat.Late)
        && threat.Early >= snapshot.SimTime && threat.Late >= threat.Early;
}

/// <summary>
/// Decides whether to drink a potion from anywhere in the inventory, and which one.
/// Order of need: health, then elemental resistance after a heavy hit, then stamina.
/// </summary>
public static class PotionPlanner
{
    public static Decision Plan(WorldSnapshot snapshot, Settings settings)
    {
        if (!SnapshotGuard.HeaderValid(snapshot))
            return Decision.None(snapshot ?? new(), "InvalidSnapshot");

        snapshot = SnapshotGuard.ForPlanning(snapshot);

        if (!settings.AutoPotionEnabled || !settings.PotionValid || !snapshot.PotionCapability)
            return Decision.None(snapshot, "Unavailable");
        if (!snapshot.CoverageComplete || snapshot.PotionWindowSafe != Knowledge.Yes)
            return Decision.None(snapshot, "UnsafePotionWindow");

        if (NeedsRestore(snapshot, settings, PotionKind.Health)
            && RecentlyHit(snapshot, settings)
            && Best(snapshot, PotionKind.Health) is { } health)
            return Drink(snapshot, health, "PotionEligible");

        if (settings.AutoResistanceEnabled)
        {
            foreach (Element element in PotionKinds.Elements)
            {
                if (snapshot.ResistanceNeeded.Contains(element)
                    && Best(snapshot, PotionKinds.ResistanceFor(element)) is { } resistance)
                    return Drink(snapshot, resistance, "ResistanceAfterHeavyHit");
            }
        }

        if (NeedsRestore(snapshot, settings, PotionKind.Stamina)
            && InOrJustAfterCombat(snapshot, settings)
            && RecentlyHit(snapshot, settings)
            && Best(snapshot, PotionKind.Stamina) is { } stamina)
            return Drink(snapshot, stamina, "PotionEligible");

        return Decision.None(snapshot, "NoUsefulPotion");
    }

    private static Decision Drink(WorldSnapshot snapshot, (InventoryItem Item, PotionDefinition Definition) chosen, string reason) =>
        new(PotionKinds.ActionFor(chosen.Definition.Kind), reason,
            snapshot.Epoch, snapshot.Cycle, snapshot.Revision, snapshot.SimTime, snapshot.SimTime,
            chosen.Item, chosen.Definition);

    /// <summary>Health or stamina is below its threshold and not already being restored by an active effect.</summary>
    private static bool NeedsRestore(WorldSnapshot snapshot, Settings settings, PotionKind kind)
    {
        bool isHealth = kind == PotionKind.Health;
        Resource resource = isHealth ? snapshot.Health : snapshot.Stamina;
        Recovery recovery = isHealth ? snapshot.HealthRecovery : snapshot.StaminaRecovery;
        double threshold = isHealth ? settings.HealthThreshold : settings.StaminaThreshold;
        return resource.Below(threshold) && recovery is (Recovery.None or Recovery.Insufficient);
    }

    /// <summary>
    /// Health lost to a hit within <see cref="Settings.HitGrace"/>. Without it a low ratio is not danger: after eating,
    /// max health/stamina rise at once while the current value catches up slowly.
    /// </summary>
    private static bool RecentlyHit(WorldSnapshot snapshot, Settings settings) =>
        snapshot.LastHitTime is double hit
        && double.IsFinite(hit)
        && hit <= snapshot.SimTime
        && snapshot.SimTime - hit <= settings.HitGrace;

    /// <summary>Stamina potions only in combat or shortly after it.</summary>
    private static bool InOrJustAfterCombat(WorldSnapshot snapshot, Settings settings) =>
        snapshot.InVerifiedCombat
        || (snapshot.LastVerifiedThreatTime is double last
            && double.IsFinite(last)
            && last <= snapshot.SimTime
            && snapshot.SimTime - last <= settings.CombatGrace);

    /// <summary>The potion of <paramref name="kind"/> to drink now, or null if none is usable.</summary>
    private static (InventoryItem Item, PotionDefinition Definition)? Best(WorldSnapshot snapshot, PotionKind kind)
    {
        var candidates = Candidates(snapshot, kind);
        return candidates.Count == 0 ? null : Rank(candidates).First();
    }

    /// <summary>Inventory potions of the right kind that vanilla would accept right now.</summary>
    private static List<(InventoryItem Item, PotionDefinition Definition)> Candidates(WorldSnapshot snapshot, PotionKind kind)
    {
        var candidates = new List<(InventoryItem Item, PotionDefinition Definition)>();
        foreach (InventoryItem item in snapshot.Inventory)
        {
            bool usable = item.ValidPosition
                && item.Quantity > 0
                && !string.IsNullOrWhiteSpace(item.Identity)
                && item.CanConsume == Knowledge.Yes
                && snapshot.Inventory.Count(other => other.X == item.X && other.Y == item.Y) == 1;
            if (!usable)
                continue;

            // The prefab must map to exactly one catalog entry; anything ambiguous is skipped.
            var definitions = snapshot.Catalog.Where(potion => potion.Prefab == item.Prefab).ToArray();
            if (definitions.Length != 1)
                continue;

            PotionDefinition definition = definitions[0];
            if (definition.Kind == kind && Cooldowns.Get(definition, snapshot) == Readiness.Ready)
                candidates.Add((item, definition));
        }
        return candidates;
    }

    /// <summary>
    /// Smallest potion first, so the big ones are kept for later. Potions of unknown size come after the
    /// known ones. Ties: hotbar first, then inventory order (row by row).
    /// </summary>
    private static IEnumerable<(InventoryItem Item, PotionDefinition Definition)> Rank(
        List<(InventoryItem Item, PotionDefinition Definition)> candidates) => candidates
        .OrderBy(c => c.Definition.UsefulRecovery.HasValue ? 0 : 1)
        .ThenBy(c => c.Definition.UsefulRecovery ?? 0)
        .ThenBy(c => c.Item.InHotbar ? 0 : 1)
        .ThenBy(c => c.Item.Y)
        .ThenBy(c => c.Item.X);
}

/// <summary>Picks one action per cycle: a dodge always wins over a potion.</summary>
public static class Arbiter
{
    public static Decision Decide(WorldSnapshot snapshot, Settings settings, ActionLedger ledger)
    {
        if (!settings.Enabled || !settings.CommonValid || !snapshot.Allowed)
            return Decision.None(snapshot, "ContextBlocked");
        if (ledger.IsBusy)
            return Decision.None(snapshot, "PendingRequest");

        Decision dodge = DodgePlanner.Plan(snapshot, settings);
        if (!dodge.IsNone && dodge.Target <= snapshot.SimTime)
            return dodge;

        // A dodge is coming soon: keep the window free instead of starting a potion animation.
        if (!dodge.IsNone)
            return dodge with { Reason = "WaitForDodge" };

        return PotionPlanner.Plan(snapshot, settings);
    }
}
