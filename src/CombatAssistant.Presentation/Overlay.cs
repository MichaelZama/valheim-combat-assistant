using CombatAssistant.Core;

namespace CombatAssistant.Presentation;
using Settings = CombatAssistant.Core.Settings;

public enum ServiceStatus { Unavailable, Disabled, Suspended, Active }
public enum FeatureStatus { Disabled, Unavailable, Suspended, DryRun, Active }
public enum PotionStatus { Unknown, NotDetected, Ready, Cooldown, Unavailable }
public sealed record OverlayPreferences(bool DodgeEnabled = true, bool PotionsEnabled = false);
public sealed record PotionView(PotionStatus Status, long? DetectedCount, long? UsableCount);
public sealed record OverlayObservation(WorldSnapshot? Snapshot = null,
    Knowledge InventoryKnown = Knowledge.Unknown, Knowledge CatalogKnown = Knowledge.Unknown,
    Knowledge ServiceAvailable = Knowledge.Unknown);
public sealed record OverlayView(bool Visible, bool Interactive, ServiceStatus Service, bool DryRun,
    bool DodgeRequested, bool PotionsRequested, FeatureStatus Dodge, FeatureStatus Potions,
    PotionView Health, PotionView Stamina);

// No Unity/Win32 assumptions: a verified host adapter must supply foreground and input events.
public sealed class OverlayController
{
    public OverlayPreferences Preferences { get; private set; }
    public Knowledge Foreground { get; private set; }
    public bool Interactive { get; private set; }
    public bool Visible => Foreground == Knowledge.Yes;

    public OverlayController(OverlayPreferences? preferences = null) => Preferences = preferences ?? new();

    public void SetForeground(Knowledge foreground)
    {
        Foreground = Enum.IsDefined(foreground) ? foreground : Knowledge.Unknown;
        if (!Visible) Interactive = false;
    }

    public bool ToggleInteraction()
    {
        if (!Visible) return false;
        Interactive = !Interactive;
        return true;
    }

    public void CloseInteraction() => Interactive = false;
    public bool ToggleDodge()
    {
        if (!Visible || !Interactive) return false;
        Preferences = Preferences with { DodgeEnabled = !Preferences.DodgeEnabled };
        return true;
    }
    public bool TogglePotions()
    {
        if (!Visible || !Interactive) return false;
        Preferences = Preferences with { PotionsEnabled = !Preferences.PotionsEnabled };
        return true;
    }

    public Settings ApplyPreferences(Settings settings) => settings with
    {
        AutoDodgeEnabled = Preferences.DodgeEnabled,
        AutoPotionEnabled = Preferences.PotionsEnabled
    };

    public WorldSnapshot ApplyContext(WorldSnapshot snapshot, Knowledge serviceAvailable) => snapshot with
    {
        ContextAllowed = !Visible || Interactive ? Knowledge.No : snapshot.ContextAllowed,
        DodgeCapability = serviceAvailable == Knowledge.Yes && snapshot.DodgeCapability,
        PotionCapability = serviceAvailable == Knowledge.Yes && snapshot.PotionCapability
    };

    public OverlayView Present(OverlayObservation observation, Settings settings)
    {
        var snapshot = observation.Snapshot;
        bool valid = SnapshotGuard.HeaderValid(snapshot);
        bool serviceReady = observation.ServiceAvailable == Knowledge.Yes && valid;
        bool suspended = !Visible || Interactive || valid && snapshot!.ContextAllowed != Knowledge.Yes;
        var service = !settings.Enabled ? ServiceStatus.Disabled : !serviceReady ? ServiceStatus.Unavailable :
            suspended ? ServiceStatus.Suspended : ServiceStatus.Active;
        FeatureStatus Feature(bool requested, bool capable) => !requested || !settings.Enabled ? FeatureStatus.Disabled :
            !serviceReady || !capable ? FeatureStatus.Unavailable : suspended ? FeatureStatus.Suspended :
            settings.DryRun ? FeatureStatus.DryRun : FeatureStatus.Active;
        return new(Visible, Interactive, service, settings.DryRun, Preferences.DodgeEnabled, Preferences.PotionsEnabled,
            Feature(Preferences.DodgeEnabled, snapshot?.DodgeCapability == true),
            Feature(Preferences.PotionsEnabled, snapshot?.PotionCapability == true),
            PotionSummary.Build(observation, PotionKind.Health), PotionSummary.Build(observation, PotionKind.Stamina));
    }
}

public static class PotionSummary
{
    public static PotionView Build(OverlayObservation observation, PotionKind kind)
    {
        var s = observation.Snapshot;
        if (!Enum.IsDefined(kind) || !SnapshotGuard.HeaderValid(s) || observation.InventoryKnown != Knowledge.Yes ||
            observation.CatalogKnown != Knowledge.Yes || s!.Inventory.IsDefault || s.Catalog.IsDefault ||
            s.Inventory.Any(x => x is null) || s.Catalog.Any(x => x is null)) return new(PotionStatus.Unknown, null, null);
        // Every inventory position counts, hotbar included; two stacks on the same position mean corrupt data.
        var slots = s.Inventory.Where(x => x.ValidPosition).ToArray();
        if (slots.GroupBy(x => (x.X, x.Y)).Any(x => x.Count() != 1) ||
            slots.Any(x => x.Quantity <= 0 || string.IsNullOrWhiteSpace(x.Identity) || string.IsNullOrWhiteSpace(x.Prefab)))
            return new(PotionStatus.Unknown, null, null);
        long detected = 0, usable = 0;
        bool unknown = false, blockedByState = false;
        foreach (var slot in slots)
        {
            var matches = s.Catalog.Where(p => p.Prefab == slot.Prefab).ToArray();
            // CatalogKnown=Yes attests a complete verified whitelist, not a guessed prefab name.
            if (matches.Length == 0) continue;
            if (matches.Length != 1 || !matches[0].Valid(s.BuildKey)) return new(PotionStatus.Unknown, null, null);
            var potion = matches[0];
            if (potion.Kind != kind) continue;
            detected += slot.Quantity;
            var readiness = Cooldowns.Get(potion, s);
            if (readiness == Readiness.Blocked) continue;
            if (readiness == Readiness.Unknown || slot.CanConsume == Knowledge.Unknown || !Enum.IsDefined(slot.CanConsume)) unknown = true;
            else if (slot.CanConsume == Knowledge.Yes) usable += slot.Quantity;
            else blockedByState = true;
        }
        if (detected == 0) return new(PotionStatus.NotDetected, 0, 0);
        if (usable > 0) return new(PotionStatus.Ready, detected, usable);
        if (unknown) return new(PotionStatus.Unknown, detected, null);
        return new(blockedByState ? PotionStatus.Unavailable : PotionStatus.Cooldown, detected, 0);
    }
}
