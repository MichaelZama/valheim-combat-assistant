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

/// <summary>Decides whether to drink a health or stamina potion from the hotbar, and which one.</summary>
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

        // Health always comes before stamina.
        foreach (ResourceKind kind in new[] { ResourceKind.Health, ResourceKind.Stamina })
        {
            bool isHealth = kind == ResourceKind.Health;
            Resource resource = isHealth ? snapshot.Health : snapshot.Stamina;
            Recovery recovery = isHealth ? snapshot.HealthRecovery : snapshot.StaminaRecovery;
            double threshold = isHealth ? settings.HealthThreshold : settings.StaminaThreshold;

            // Below the threshold and not already being restored by an active effect.
            if (!resource.Below(threshold) || recovery is not (Recovery.None or Recovery.Insufficient))
                continue;

            // Stamina potions only in combat or shortly after it.
            if (kind == ResourceKind.Stamina && !InOrJustAfterCombat(snapshot, settings))
                continue;

            var candidates = Candidates(snapshot, kind);
            var chosen = Rank(candidates, resource).FirstOrDefault();
            if (chosen.Item is not null)
            {
                return new Decision(isHealth ? ActionKind.HealthPotion : ActionKind.StaminaPotion, "PotionEligible",
                    snapshot.Epoch, snapshot.Cycle, snapshot.Revision, snapshot.SimTime, snapshot.SimTime,
                    chosen.Item, chosen.Definition);
            }
        }

        return Decision.None(snapshot, "NoUsefulPotion");
    }

    private static bool InOrJustAfterCombat(WorldSnapshot snapshot, Settings settings) =>
        snapshot.InVerifiedCombat
        || (snapshot.LastVerifiedThreatTime is double last
            && double.IsFinite(last)
            && last <= snapshot.SimTime
            && snapshot.SimTime - last <= settings.CombatGrace);

    /// <summary>Hotbar potions of the right kind that vanilla would accept right now.</summary>
    private static List<(HotbarItem Item, PotionDefinition Definition)> Candidates(WorldSnapshot snapshot, ResourceKind kind)
    {
        var candidates = new List<(HotbarItem Item, PotionDefinition Definition)>();
        foreach (HotbarItem slot in snapshot.Hotbar)
        {
            bool usableSlot = slot.Slot is >= 1 and <= 8
                && slot.Quantity > 0
                && !string.IsNullOrWhiteSpace(slot.Identity)
                && slot.CanConsume == Knowledge.Yes
                && snapshot.Hotbar.Count(other => other.Slot == slot.Slot) == 1;
            if (!usableSlot)
                continue;

            // The prefab must map to exactly one catalog entry; anything ambiguous is skipped.
            var definitions = snapshot.Catalog.Where(potion => potion.Prefab == slot.Prefab).ToArray();
            if (definitions.Length != 1)
                continue;

            PotionDefinition definition = definitions[0];
            if (definition.Kind == kind && Cooldowns.Get(definition, snapshot) == Readiness.Ready)
                candidates.Add((slot, definition));
        }
        return candidates;
    }

    /// <summary>
    /// Fastest and least wasteful potion first. If any candidate's benefit is unknown,
    /// fall back to plain slot order instead of guessing.
    /// </summary>
    private static IEnumerable<(HotbarItem Item, PotionDefinition Definition)> Rank(
        List<(HotbarItem Item, PotionDefinition Definition)> candidates, Resource resource)
    {
        bool benefitsKnown = candidates.All(c => c.Definition.UsefulRecovery.HasValue && c.Definition.RecoveryDelay.HasValue);
        if (!benefitsKnown)
            return candidates.OrderBy(c => c.Item.Slot);

        double missing = resource.Maximum - resource.Current;
        return candidates
            .OrderBy(c => c.Definition.RecoveryDelay)
            .ThenBy(c => Math.Max(0, c.Definition.UsefulRecovery!.Value - missing)) // wasted amount
            .ThenBy(c => c.Item.Slot);
    }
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
