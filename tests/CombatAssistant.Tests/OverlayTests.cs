using System.Collections.Immutable;
using CombatAssistant.Core;
using CombatAssistant.Presentation;
using Xunit;

namespace CombatAssistant.Tests;

public class OverlayTests
{
    private static OverlayObservation Known(WorldSnapshot? s = null) => new(s ?? Samples.Snapshot(), Knowledge.Yes, Knowledge.Yes, Knowledge.Yes);
    [Fact] public void FocusHidesPanelClosesInteractionAndKeepsPreferences()
    {
        var controller = new OverlayController();
        Assert.False(controller.Visible);
        Assert.False(controller.ToggleInteraction());
        controller.SetForeground(Knowledge.Yes);
        Assert.True(controller.Visible);
        Assert.False(controller.TogglePotions());
        controller.ToggleInteraction();
        controller.TogglePotions();
        controller.ToggleDodge();
        controller.SetForeground(Knowledge.No);
        Assert.False(controller.Visible);
        Assert.False(controller.Interactive);
        Assert.True(controller.Preferences.PotionsEnabled);
        Assert.False(controller.Preferences.DodgeEnabled);
        controller.SetForeground(Knowledge.Yes);
        Assert.True(controller.Visible);
        Assert.False(controller.Interactive);
    }
    [Theory][InlineData(Knowledge.No)][InlineData(Knowledge.Unknown)][InlineData((Knowledge)77)]
    public void UnknownOrLostFocusCannotSend(Knowledge focus)
    {
        var c = new OverlayController(new(true, true));
        c.SetForeground(focus);
        var s = c.ApplyContext(Samples.Snapshot(), Knowledge.Yes);
        Assert.True(Arbiter.Decide(s, c.ApplyPreferences(Samples.Live), new()).IsNone);
        Assert.False(c.Visible);
    }
    [Fact] public void InteractionSuspendsBothActionsEvenWhenDryRunDisabled()
    {
        var c = new OverlayController(new(true, true));
        c.SetForeground(Knowledge.Yes); c.ToggleInteraction();
        var s = Samples.Snapshot() with { Threats = [Samples.Threat()] };
        Assert.True(Arbiter.Decide(c.ApplyContext(s, Knowledge.Yes), c.ApplyPreferences(Samples.Live), new()).IsNone);
        Assert.Equal(ServiceStatus.Suspended, c.Present(Known(s), Samples.Live).Service);
    }
    [Fact] public void IndependentSwitchesActuallyAffectPlanning()
    {
        var c = new OverlayController(); c.SetForeground(Knowledge.Yes);
        var s = Samples.Snapshot() with { Threats = [Samples.Threat()] };
        Assert.Equal(ActionKind.Dodge, Arbiter.Decide(s, c.ApplyPreferences(Samples.Live), new()).Kind);
        c.ToggleInteraction(); c.ToggleDodge(); c.CloseInteraction();
        Assert.True(Arbiter.Decide(s, c.ApplyPreferences(Samples.Live), new()).IsNone);
        c.ToggleInteraction(); c.TogglePotions(); c.CloseInteraction();
        Assert.Equal(ActionKind.HealthPotion, Arbiter.Decide(s, c.ApplyPreferences(Samples.Live), new()).Kind);
    }
    [Fact] public void DryRunNeverLooksLikeOperationalAutomaticActions()
    {
        var c = new OverlayController(new(true, true)); c.SetForeground(Knowledge.Yes);
        var view = c.Present(Known(), new());
        Assert.True(view.DryRun);
        Assert.Equal(FeatureStatus.DryRun, view.Dodge);
        Assert.Equal(FeatureStatus.DryRun, view.Potions);
        Assert.Equal(ServiceStatus.Active, view.Service);
    }
    [Fact] public void UnverifiedServiceAndInventoryAreNotShownAsActiveOrEmpty()
    {
        var c = new OverlayController(new(true, true)); c.SetForeground(Knowledge.Yes);
        var view = c.Present(new(), new());
        Assert.Equal(ServiceStatus.Unavailable, view.Service);
        Assert.Equal(FeatureStatus.Unavailable, view.Dodge);
        Assert.Equal(PotionStatus.Unknown, view.Health.Status);
        Assert.Null(view.Health.DetectedCount);
        Assert.True(Arbiter.Decide(c.ApplyContext(Samples.Snapshot(), Knowledge.Unknown), c.ApplyPreferences(Samples.Live), new()).IsNone);
    }
    [Theory][InlineData(PotionKind.Health)][InlineData(PotionKind.Stamina)]
    public void CountsOnlyVerifiedInventoryPotions(PotionKind kind)
    {
        var result = PotionSummary.Build(Known(), kind);
        Assert.Equal(PotionStatus.Ready, result.Status);
        Assert.Equal(2, result.DetectedCount);
        Assert.Equal(2, result.UsableCount);
    }
    [Fact] public void CooldownKeepsDetectedCountAndUsesActualEffects()
    {
        var p = Samples.Potion() with { BlockingEffects = ["block"] };
        var s = Samples.Snapshot() with { Catalog = [p], ActiveEffects = ImmutableHashSet.Create("block") };
        var result = PotionSummary.Build(Known(s), PotionKind.Health);
        Assert.Equal(PotionStatus.Cooldown, result.Status); Assert.Equal(2, result.DetectedCount); Assert.Equal(0, result.UsableCount);
        Assert.Equal(PotionStatus.Unknown, PotionSummary.Build(Known(s with { EffectsKnown = false }), PotionKind.Health).Status);
    }
    [Fact] public void EmptyKnownInventoryDiffersFromUnknownInventory()
    {
        Assert.Equal(PotionStatus.NotDetected, PotionSummary.Build(Known(Samples.Snapshot() with { Inventory = [] }), PotionKind.Health).Status);
        Assert.Equal(PotionStatus.Unknown, PotionSummary.Build(Known() with { InventoryKnown = Knowledge.Unknown }, PotionKind.Health).Status);
    }
    [Fact] public void BackpackCountsAndDuplicatePositionsAreUnknown()
    {
        var s = Samples.Snapshot() with { Inventory = [new(4, 3, "backpack", "test.hp", 99, Knowledge.Yes)] };
        var view = PotionSummary.Build(Known(s), PotionKind.Health);
        Assert.Equal(PotionStatus.Ready, view.Status);
        Assert.Equal(99, view.DetectedCount);
        s = s with { Inventory = [new(0, 0, "a", "test.hp", 1, Knowledge.Yes), new(0, 0, "b", "test.hp", 2, Knowledge.Yes)] };
        Assert.Equal(PotionStatus.Unknown, PotionSummary.Build(Known(s), PotionKind.Health).Status);
    }
    [Fact] public void WrongBuildNeverProducesPotionDetection()
    {
        var s = Samples.Snapshot() with { BuildKey = "unverified" };
        Assert.Equal(PotionStatus.Unknown, PotionSummary.Build(Known(s), PotionKind.Health).Status);
    }
    [Fact] public void DisabledPreferencesStillShowInventory()
    {
        var c = new OverlayController(new(false, false)); c.SetForeground(Knowledge.Yes);
        var view = c.Present(Known(), new());
        Assert.Equal(FeatureStatus.Disabled, view.Potions);
        Assert.Equal(PotionStatus.Ready, view.Health.Status);
    }
}
