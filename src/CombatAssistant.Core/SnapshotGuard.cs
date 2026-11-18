namespace CombatAssistant.Core;

public static class SnapshotGuard
{
    public static bool HeaderValid(WorldSnapshot? snapshot) => snapshot is not null &&
        snapshot.Epoch >= 0 && snapshot.Cycle >= 0 &&
        double.IsFinite(snapshot.SimTime) && snapshot.SimTime >= 0 &&
        double.IsFinite(snapshot.MonotonicTime) && snapshot.MonotonicTime >= 0 &&
        snapshot.Revision.Player >= 0 && snapshot.Revision.Inventory >= 0 &&
        snapshot.Revision.Effects >= 0 && snapshot.Revision.Input >= 0;

    public static bool ThreatValid(Threat? threat) => threat is not null &&
        threat.Key.Epoch >= 0 && !string.IsNullOrWhiteSpace(threat.Key.SourceId) &&
        threat.Key.Generation >= 0 && threat.Key.AttackSequence >= 0 && threat.Key.HitIndex >= 0 &&
        double.IsFinite(threat.Early) && double.IsFinite(threat.Late) &&
        threat.Early >= 0 && threat.Late >= threat.Early &&
        double.IsFinite(threat.Confidence) && threat.Confidence >= 0 && threat.Confidence <= 1;

    public static bool SamePotion(PotionDefinition? left, PotionDefinition? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left.BlockingEffects.IsDefault || right.BlockingEffects.IsDefault || left.BlocksPotions.IsDefault || right.BlocksPotions.IsDefault) return false;
        return left.BlockingEffects.SequenceEqual(right.BlockingEffects) && left.BlocksPotions.SequenceEqual(right.BlocksPotions) &&
            (left with { BlockingEffects = right.BlockingEffects, BlocksPotions = right.BlocksPotions }) == right;
    }

    // Missing data is not an empty, safe world. Restrict only the affected capability.
    public static WorldSnapshot ForPlanning(WorldSnapshot snapshot)
    {
        bool threatsKnown = !snapshot.Threats.IsDefault && snapshot.Threats.All(ThreatValid);
        bool potionsKnown = !snapshot.Inventory.IsDefault && snapshot.Inventory.All(item => item is not null) &&
            !snapshot.Catalog.IsDefault && snapshot.Catalog.All(item => item is not null) &&
            snapshot.ActiveEffects is not null && snapshot.ActiveEffects.All(id => !string.IsNullOrWhiteSpace(id)) &&
            snapshot.ResistanceNeeded is not null;
        bool directionsKnown = !snapshot.Directions.IsDefault && snapshot.Directions.All(item => item is not null);
        return snapshot with
        {
            CoverageComplete = snapshot.CoverageComplete && threatsKnown,
            PotionCapability = snapshot.PotionCapability && potionsKnown,
            DodgeCapability = snapshot.DodgeCapability && directionsKnown && threatsKnown
        };
    }
}
