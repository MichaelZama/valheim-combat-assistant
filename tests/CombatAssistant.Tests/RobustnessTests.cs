using System.Collections.Immutable;
using CombatAssistant.Core;
using Xunit;

namespace CombatAssistant.Tests;

public class RobustnessTests
{
    [Theory]
    [InlineData("hotbar")][InlineData("catalog")][InlineData("effects")][InlineData("item")][InlineData("definition")]
    public void MissingPotionDataBlocksOnlyPotions(string missing)
    {
        var s = Samples.Snapshot();
        s = missing switch
        {
            "hotbar" => s with { Inventory = default },
            "catalog" => s with { Catalog = default },
            "effects" => s with { ActiveEffects = null! },
            "item" => s with { Inventory = [null!] },
            _ => s with { Catalog = [null!] }
        };
        Assert.True(PotionPlanner.Plan(s, new()).IsNone);
        s = s with { Threats = [Samples.Threat()] };
        Assert.Equal(ActionKind.Dodge, Arbiter.Decide(s, new(), new()).Kind);
    }

    [Theory][InlineData("default")][InlineData("null")][InlineData("nan")][InlineData("identity")]
    public void MissingThreatCoverageCannotDeclareSafePotionWindow(string corruption)
    {
        var s = Samples.Snapshot();
        s = corruption switch
        {
            "default" => s with { Threats = default },
            "null" => s with { Threats = [null!] },
            "nan" => s with { Threats = [Samples.Threat() with { Confidence = double.NaN }] },
            _ => s with { Threats = [Samples.Threat() with { Key = new(1, "", 0, 0, 0) }] }
        };
        Assert.True(Arbiter.Decide(s, new(), new()).IsNone);
    }

    [Fact]
    public void MissingDirectionsStillAllowsEligibleHealthPotion()
    {
        var s = Samples.Snapshot() with { Directions = default, Threats = [Samples.Threat()] };
        Assert.Equal(ActionKind.HealthPotion, Arbiter.Decide(s, new(), new()).Kind);
    }

    [Theory][InlineData(double.NaN)][InlineData(double.PositiveInfinity)][InlineData(-1)]
    public void CorruptNewEpochCannotErasePendingRequest(double invalid)
    {
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);
        var s = Samples.Snapshot();
        engine.Step(s, Samples.Defaults, () => s);
        var id = engine.Ledger.Id;
        Assert.True(engine.Step(s with { Epoch = 2, SimTime = invalid }, Samples.Defaults, () => s).IsNone);
        Assert.Equal(id, engine.Ledger.Id);
        Assert.Equal(TransactionState.Submitted, engine.Ledger.State);
        Assert.Equal(1, gateway.Sends);
    }

    [Fact]
    public void NullCommitSnapshotIsDiscardedAndFreshCycleCanRetry()
    {
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);
        var s = Samples.Snapshot();
        Assert.Equal("CommitChanged", engine.Step(s, Samples.Defaults, () => null!).Reason);
        Assert.Equal(0, gateway.Sends);
        var next = s with { Cycle = 2 };
        engine.Step(next, Samples.Defaults, () => next);
        Assert.Equal(1, gateway.Sends);
    }

    [Fact]
    public void UnknownRecoveryEnumDoesNotAuthorizeConsumption()
    {
        Assert.True(PotionPlanner.Plan(Samples.Snapshot() with { HealthRecovery = (Recovery)77 }, new()).IsNone);
    }

    [Fact]
    public void MissingEffectIdentityIsNotACooldownFreeDefinition()
    {
        var p = Samples.Potion() with { BlockingEffects = [""] };
        Assert.Equal(Readiness.Unknown, Cooldowns.Get(p, Samples.Snapshot()));
    }

    private static (ActionLedger Ledger, RequestId Id) Pending()
    {
        var ledger = new ActionLedger();
        ledger.Reset(1);
        var decision = PotionPlanner.Plan(Samples.Snapshot(), new());
        var id = ledger.Reserve(decision, 20)!.Value;
        ledger.Record(id, Receipt.Submitted, 20, Samples.Defaults);
        return (ledger, id);
    }

    [Theory][InlineData(double.NaN)][InlineData(double.PositiveInfinity)][InlineData(19)][InlineData(-1)]
    public void InvalidConfirmationTimeDoesNotPoisonLaterValidConfirmation(double time)
    {
        var (ledger, id) = Pending();
        Assert.False(ledger.Observe(id, true, time, Samples.Defaults));
        Assert.Equal(TransactionState.Submitted, ledger.State);
        Assert.True(ledger.Observe(id, true, 21, Samples.Defaults));
        ledger.Tick(22, Knowledge.Yes, Samples.Defaults);
        Assert.False(ledger.IsBusy);
    }

    [Fact]
    public void DuplicateAndBackwardResetCannotEraseReservation()
    {
        var (ledger, id) = Pending();
        ledger.Reset(1);
        ledger.Reset(0);
        Assert.Equal(id, ledger.Id);
        ledger.Reset(2);
        Assert.False(ledger.Observe(id, true, 21, Samples.Defaults));
        Assert.False(ledger.IsBusy);
    }

    [Fact]
    public void TimeoutNeverRetriesEvenAfterLongDelayAndClockRegression()
    {
        var (ledger, id) = Pending();
        Assert.True(ledger.Tick(22, Knowledge.Yes, Samples.Defaults));
        Assert.Equal(TransactionState.Unknown, ledger.State);
        Assert.False(ledger.Observe(id, true, 21, Samples.Defaults));
        Assert.True(ledger.Tick(1_000_000, Knowledge.Yes, Samples.Defaults));
        Assert.Equal(TransactionState.Unknown, ledger.State);
        Assert.True(ledger.Observe(id, false, 1_000_001, Samples.Defaults));
        ledger.Tick(1_000_002, Knowledge.Yes, Samples.Defaults);
        Assert.False(ledger.IsBusy);
    }

    [Fact]
    public void SynchronousConfirmationSurvivesReceiptAndGatewayException()
    {
        var s = Samples.Snapshot();
        var gateway = new CallbackGateway();
        var engine = new AssistantEngine(gateway);
        gateway.Callback = id => engine.Ledger.Observe(id, true, 20, Samples.Defaults);
        engine.Step(s, Samples.Defaults, () => s);
        Assert.Equal(TransactionState.Confirmed, engine.Ledger.State);
        Assert.True(gateway.Cleanups > 0);
    }

    [Fact]
    public void FreshEquivalentCatalogIsComparedByValue()
    {
        var p = Samples.Potion() with { BlockingEffects = ["absent"], BlocksPotions = ["test.sp"] };
        var s = Samples.Snapshot() with { Catalog = [p] };
        var fresh = s with { Catalog = [p with { BlockingEffects = ImmutableArray.Create("absent"), BlocksPotions = ImmutableArray.Create("test.sp") }] };
        var gateway = new FakeGateway();
        new AssistantEngine(gateway).Step(s, Samples.Defaults, () => fresh);
        Assert.Equal(1, gateway.Sends);
    }

    [Fact]
    public void SceneMayResetSimulationButNotMonotonicClock()
    {
        var engine = new AssistantEngine(new FakeGateway());
        var s = Samples.Snapshot();
        engine.Step(s, new(), () => s);
        Assert.Equal("StaleSnapshot", engine.Step(s with { Epoch = 2, SimTime = 0, MonotonicTime = 1 }, new(), () => s).Reason);
        var next = s with { Epoch = 2, SimTime = 0, MonotonicTime = 21, LastHitTime = 0 };
        Assert.Equal(ActionKind.HealthPotion, engine.Step(next, new(), () => next).Kind);
    }

    [Fact]
    public void InvalidReceiptLocksTransactionUnknown()
    {
        var s = Samples.Snapshot();
        var gateway = new FakeGateway { Result = (Receipt)42 };
        var engine = new AssistantEngine(gateway);
        engine.Step(s, Samples.Defaults, () => s);
        Assert.Equal(TransactionState.Unknown, engine.Ledger.State);
    }

    [Fact]
    public void InvalidTrackerCaptureDoesNotRemoveValidThreats()
    {
        var tracker = new ThreatTracker();
        tracker.Add(Samples.Threat());
        Assert.Empty(tracker.Capture(1, double.PositiveInfinity));
        Assert.False(tracker.CoverageComplete);
        Assert.Single(tracker.Capture(1, 10));
    }


    [Fact]
    public void OldClockAfterTimeoutCannotClearLedgerWithNewEpoch()
    {
        var s = Samples.Snapshot();
        var engine = new AssistantEngine(new FakeGateway());
        engine.Step(s, Samples.Defaults, () => s);
        engine.Ledger.Tick(30, Knowledge.Yes, Samples.Defaults);
        var id = engine.Ledger.Id;
        Assert.Equal("StaleSnapshot", engine.Step(s with { Epoch = 2, MonotonicTime = 25 }, Samples.Defaults, () => s).Reason);
        Assert.Equal(id, engine.Ledger.Id);
        Assert.Equal(TransactionState.Unknown, engine.Ledger.State);
    }

    [Fact]
    public void FaultedPotionCapabilityDoesNotDisableDodgeAfterReconciliation()
    {
        var gateway = new FakeGateway { Throw = true };
        var engine = new AssistantEngine(gateway);
        var s = Samples.Snapshot();
        engine.Step(s, Samples.Defaults, () => s);
        engine.Ledger.Observe(engine.Ledger.Id!.Value, false, 21, Samples.Defaults);
        engine.Ledger.Tick(22, Knowledge.Yes, Samples.Defaults);
        gateway.Throw = false;
        var next = s with { Cycle = 2, MonotonicTime = 22, Threats = [Samples.Threat()] };
        Assert.Equal(ActionKind.Dodge, engine.Step(next, Samples.Defaults, () => next).Kind);
        Assert.Equal(2, gateway.Sends);
    }

    [Fact]
    public void CleanupFailureNeverEscapesOrEnablesActions()
    {
        var engine = new AssistantEngine(new CleanupFailureGateway());
        var s = Samples.Snapshot();
        Assert.True(engine.Step(s, Samples.Defaults, () => s).IsNone);
        engine.Suspend();
        Assert.Contains("Cleanup", engine.LastFault);
    }

    private sealed class CleanupFailureGateway : IVanillaActionGateway
    {
        public Receipt RequestDodge(DodgeRequest request) => throw new Xunit.Sdk.XunitException("Must not submit");
        public Receipt RequestPotion(PotionRequest request) => throw new Xunit.Sdk.XunitException("Must not submit");
        public void ReleaseSyntheticContribution() => throw new InvalidOperationException("Cleanup failure");
    }

    private sealed class CallbackGateway : IVanillaActionGateway
    {
        public Action<RequestId>? Callback;
        public int Cleanups;
        public Receipt RequestDodge(DodgeRequest request) => Send(request.Id);
        public Receipt RequestPotion(PotionRequest request) => Send(request.Id);
        private Receipt Send(RequestId id) { Callback!(id); throw new InvalidOperationException("After confirmation"); }
        public void ReleaseSyntheticContribution() => Cleanups++;
    }
}
