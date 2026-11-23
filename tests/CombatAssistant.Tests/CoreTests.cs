using System.Collections.Immutable;
using CombatAssistant.Core;
using Xunit;

namespace CombatAssistant.Tests;

/// <summary>Synthetic test data. None of it is a real Valheim profile.</summary>
public static class Samples
{
    public static PotionDefinition Potion(PotionKind kind = PotionKind.Health, string prefab = "test.hp") =>
        new(prefab, kind, "synthetic", "test-only", true, true, true, true, [], [], UsefulRecovery: 40, RecoveryDelay: 0);

    /// <summary>A snapshot where everything is allowed: low health and stamina, potions in slots 1 and 8, one safe direction.</summary>
    public static WorldSnapshot Snapshot() => new()
    {
        Epoch = 1,
        Cycle = 1,
        SimTime = 10,
        MonotonicTime = 20,
        BuildKey = "synthetic",
        LocalControlled = Knowledge.Yes,
        ContextAllowed = Knowledge.Yes,
        ManualOverride = Knowledge.No,
        PotionCapability = true,
        DodgeCapability = true,
        CoverageComplete = true,
        EffectsKnown = true,
        CanDodge = Knowledge.Yes,
        PotionWindowSafe = Knowledge.Yes,
        Health = new(30, 100),
        Stamina = new(25, 100),
        HealthRecovery = Recovery.None,
        StaminaRecovery = Recovery.None,
        LastHitTime = 9,
        Catalog = [Potion(), Potion(PotionKind.Stamina, "test.sp")],
        Inventory = [new(0, 0, "hp-id", "test.hp", 2, Knowledge.Yes), new(7, 0, "sp-id", "test.sp", 2, Knowledge.Yes)],
        Timing = new(LatencyMin: 0, LatencyMax: 0, IStart: 0, IEnd: 1, Margin: 0, Verified: true),
        Directions = [new(Direction.Left, Knowledge.Yes, 0, 0)],
    };

    /// <summary>
    /// Full health and stamina, with one fire, frost and poison resistance potion in row 2 of the backpack.
    /// Each potion is blocked by its own effect (<c>se:fire</c>, <c>se:frost</c>, <c>se:poison</c>).
    /// </summary>
    public static WorldSnapshot WithResistances() => Snapshot() with
    {
        Health = new(100, 100),
        Stamina = new(100, 100),
        Catalog =
        [
            Potion(PotionKind.FireResistance, "test.fire") with { BlockingEffects = ["se:fire"], UsefulRecovery = null },
            Potion(PotionKind.FrostResistance, "test.frost") with { BlockingEffects = ["se:frost"], UsefulRecovery = null },
            Potion(PotionKind.PoisonResistance, "test.poison") with { BlockingEffects = ["se:poison"], UsefulRecovery = null },
        ],
        Inventory =
        [
            new(0, 2, "fire-id", "test.fire", 1, Knowledge.Yes),
            new(1, 2, "frost-id", "test.frost", 1, Knowledge.Yes),
            new(2, 2, "poison-id", "test.poison", 1, Knowledge.Yes),
        ],
    };

    /// <summary>A calibrated, certain hit landing between 10.2 and 10.3 s.</summary>
    public static Threat Threat(int hit = 0) =>
        new(new(1, "enemy", 1, 1, hit), Early: 10.2, Late: 10.3, Confidence: .99, Verified: true, Pve: true, Dodgeable: true);

    public static Settings Defaults => new();
}

/// <summary>Records requests instead of touching a game.</summary>
public sealed class FakeGateway : IVanillaActionGateway
{
    public int Sends;
    public int Releases;
    public bool Throw;
    public Receipt Result = Receipt.Submitted;
    public readonly HashSet<RequestId> Ids = [];
    public PotionRequest? LastPotion;

    public Receipt RequestDodge(DodgeRequest request) => Send(request.Id);

    public Receipt RequestPotion(PotionRequest request)
    {
        LastPotion = request;
        return Send(request.Id);
    }
    public void ReleaseSyntheticContribution() => Releases++;

    private Receipt Send(RequestId id)
    {
        Assert.True(Ids.Add(id), "A request id was reused.");
        Sends++;
        if (Throw)
            throw new InvalidOperationException("synthetic");
        return Result;
    }
}

public class CoreTests
{
    // ---- Potions ----

    [Theory]
    [InlineData(30, true)]
    [InlineData(29.99, true)]
    [InlineData(30.01, false)]
    public void Health_threshold_is_inclusive(double health, bool eligible)
    {
        var snapshot = Samples.Snapshot() with { Health = new(health, 100) };

        Assert.Equal(eligible, !PotionPlanner.Plan(snapshot, new()).IsNone);
    }

    [Theory]
    [InlineData(25, 100, true)]
    [InlineData(25, 99, false)]
    [InlineData(50, 200, true)]
    public void Threshold_uses_the_current_maximum(double stamina, double maximum, bool eligible)
    {
        var snapshot = Samples.Snapshot() with { Health = new(100, 100), Stamina = new(stamina, maximum), InVerifiedCombat = true };

        Assert.Equal(eligible, PotionPlanner.Plan(snapshot, new()).Kind == ActionKind.StaminaPotion);
    }

    [Theory]
    [InlineData(double.NaN, 100)]
    [InlineData(double.PositiveInfinity, 100)]
    [InlineData(1, 0)]
    [InlineData(-1, 100)]
    public void Invalid_resource_values_never_trigger_a_potion(double value, double maximum)
    {
        var snapshot = Samples.Snapshot() with { Health = new(value, maximum) };

        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);
    }

    [Fact]
    public void Unknown_health_or_invalid_settings_never_trigger_a_potion()
    {
        var unknownHealth = Samples.Snapshot() with { Health = new(0, 100, Known: false) };

        Assert.True(PotionPlanner.Plan(unknownHealth, new()).IsNone);
        Assert.True(PotionPlanner.Plan(Samples.Snapshot(), new() { HealthThreshold = double.NaN }).IsNone);
    }

    [Theory]
    [InlineData(0, 0, true)]  // hotbar key 1
    [InlineData(7, 0, true)]  // hotbar key 8
    [InlineData(3, 2, true)]  // backpack
    [InlineData(-1, 0, false)]
    [InlineData(0, -1, false)]
    public void Any_inventory_position_is_used(int x, int y, bool expected)
    {
        var snapshot = Samples.Snapshot() with { Inventory = [new(x, y, "id", "test.hp", 1, Knowledge.Yes)] };

        Assert.Equal(expected, !PotionPlanner.Plan(snapshot, new()).IsNone);
    }

    [Fact]
    public void Cooldown_follows_active_effects_and_is_unknown_without_them()
    {
        var potion = Samples.Potion() with { BlockingEffects = ["block"] };
        var snapshot = Samples.Snapshot() with { ActiveEffects = ImmutableHashSet.Create("block") };

        Assert.Equal(Readiness.Blocked, Cooldowns.Get(potion, snapshot));
        Assert.Equal(Readiness.Unknown, Cooldowns.Get(potion, snapshot with { EffectsKnown = false }));
    }

    [Fact]
    public void Cooldowns_can_block_one_way_only()
    {
        var health = Samples.Potion() with { BlockingEffects = ["hp-block"] };
        var stamina = Samples.Potion(PotionKind.Stamina, "test.sp") with { BlockingEffects = ["hp-block", "sp-block"] };

        var staminaActive = Samples.Snapshot() with { ActiveEffects = ImmutableHashSet.Create("sp-block") };
        Assert.Equal(Readiness.Ready, Cooldowns.Get(health, staminaActive));
        Assert.Equal(Readiness.Blocked, Cooldowns.Get(stamina, staminaActive));

        var healthActive = Samples.Snapshot() with { ActiveEffects = ImmutableHashSet.Create("hp-block") };
        Assert.Equal(Readiness.Blocked, Cooldowns.Get(health, healthActive));
        Assert.Equal(Readiness.Blocked, Cooldowns.Get(stamina, healthActive));
    }

    [Theory]
    [InlineData(null, false)]   // never hit: low health after eating food
    [InlineData(-1.0, false)]   // hit 11 s ago, outside the 10 s window
    [InlineData(0.0, true)]     // hit exactly 10 s ago
    [InlineData(9.5, true)]
    [InlineData(11.0, false)]   // in the future: invalid
    public void Health_and_stamina_potions_need_a_recent_hit(double? lastHit, bool eligible)
    {
        var health = Samples.Snapshot() with { LastHitTime = lastHit };
        Assert.Equal(eligible, PotionPlanner.Plan(health, new()).Kind == ActionKind.HealthPotion);

        var stamina = health with { Health = new(100, 100), InVerifiedCombat = true };
        Assert.Equal(eligible, PotionPlanner.Plan(stamina, new()).Kind == ActionKind.StaminaPotion);
    }

    [Fact]
    public void Active_recovery_and_no_combat_prevent_potions()
    {
        var snapshot = Samples.Snapshot() with { HealthRecovery = Recovery.Sufficient };
        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);

        snapshot = snapshot with { HealthRecovery = Recovery.Unknown };
        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);

        // Stamina potion: last threat 4 s ago is outside the 3 s grace period, 3 s ago is inside.
        snapshot = snapshot with { Health = new(100, 100), LastVerifiedThreatTime = 6 };
        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);

        snapshot = snapshot with { LastVerifiedThreatTime = 7 };
        Assert.Equal(ActionKind.StaminaPotion, PotionPlanner.Plan(snapshot, new()).Kind);
    }

    [Fact]
    public void Smallest_potion_is_drunk_first_wherever_it_is()
    {
        var snapshot = Samples.Snapshot() with
        {
            Catalog =
            [
                Samples.Potion(prefab: "minor") with { UsefulRecovery = 50 },
                Samples.Potion(prefab: "medium") with { UsefulRecovery = 75 },
                Samples.Potion(prefab: "major") with { UsefulRecovery = 100 },
            ],
            Inventory =
            [
                new(0, 0, "a", "major", 1, Knowledge.Yes),
                new(1, 0, "b", "medium", 1, Knowledge.Yes),
                new(5, 3, "c", "minor", 1, Knowledge.Yes), // deep in the backpack
            ]
        };

        Assert.Equal("minor", PotionPlanner.Plan(snapshot, new()).Item!.Prefab);

        // With the small one gone, the next size up.
        snapshot = snapshot with { Inventory = snapshot.Inventory.RemoveAt(2) };
        Assert.Equal("medium", PotionPlanner.Plan(snapshot, new()).Item!.Prefab);
    }

    [Fact]
    public void Same_size_prefers_the_hotbar_then_inventory_order()
    {
        var snapshot = Samples.Snapshot() with
        {
            Inventory =
            [
                new(2, 1, "backpack", "test.hp", 1, Knowledge.Yes),
                new(6, 0, "hotbar-7", "test.hp", 1, Knowledge.Yes),
                new(3, 0, "hotbar-4", "test.hp", 1, Knowledge.Yes),
            ]
        };
        Assert.Equal("hotbar-4", PotionPlanner.Plan(snapshot, new()).Item!.Identity);

        snapshot = snapshot with { Inventory = [new(4, 2, "row-2", "test.hp", 1, Knowledge.Yes), new(7, 1, "row-1", "test.hp", 1, Knowledge.Yes)] };
        Assert.Equal("row-1", PotionPlanner.Plan(snapshot, new()).Item!.Identity);
    }

    [Fact]
    public void Unknown_size_comes_after_known_sizes()
    {
        var snapshot = Samples.Snapshot() with
        {
            Catalog = [Samples.Potion(prefab: "unknown") with { UsefulRecovery = null }, Samples.Potion(prefab: "known") with { UsefulRecovery = 200 }],
            Inventory = [new(0, 0, "u", "unknown", 1, Knowledge.Yes), new(1, 0, "k", "known", 1, Knowledge.Yes)]
        };

        Assert.Equal("known", PotionPlanner.Plan(snapshot, new()).Item!.Prefab);
    }

    [Fact]
    public void Two_stacks_on_one_position_or_ambiguous_catalog_are_skipped()
    {
        var snapshot = Samples.Snapshot() with
        {
            Inventory = [new(0, 0, "a", "test.hp", 1, Knowledge.Yes), new(0, 0, "b", "test.hp", 1, Knowledge.Yes)]
        };
        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);

        snapshot = Samples.Snapshot() with { Catalog = [Samples.Potion(), Samples.Potion()] };
        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);
    }

    // ---- Resistance potions ----

    [Theory]
    [InlineData(Element.Fire, PotionKind.FireResistance)]
    [InlineData(Element.Frost, PotionKind.FrostResistance)]
    [InlineData(Element.Poison, PotionKind.PoisonResistance)]
    public void Heavy_elemental_hit_drinks_the_matching_resistance(Element element, PotionKind expected)
    {
        var snapshot = Samples.WithResistances() with { ResistanceNeeded = ImmutableHashSet.Create(element) };

        var decision = PotionPlanner.Plan(snapshot, new());

        Assert.Equal(ActionKind.ResistancePotion, decision.Kind);
        Assert.Equal(expected, decision.Potion!.Kind);
    }

    [Fact]
    public void No_heavy_elemental_hit_means_no_resistance_potion()
    {
        Assert.True(PotionPlanner.Plan(Samples.WithResistances(), new()).IsNone);
    }

    [Fact]
    public void Resistance_on_cooldown_is_not_drunk()
    {
        var snapshot = Samples.WithResistances() with
        {
            ResistanceNeeded = ImmutableHashSet.Create(Element.Fire),
            ActiveEffects = ImmutableHashSet.Create("se:fire"),
        };

        Assert.True(PotionPlanner.Plan(snapshot, new()).IsNone);
    }

    [Fact]
    public void Low_health_comes_before_resistance_and_resistance_before_stamina()
    {
        var snapshot = Samples.Snapshot() with
        {
            Catalog = [.. Samples.WithResistances().Catalog, Samples.Potion(), Samples.Potion(PotionKind.Stamina, "test.sp")],
            Inventory =
            [
                .. Samples.WithResistances().Inventory,
                new(0, 0, "hp", "test.hp", 1, Knowledge.Yes),
                new(1, 0, "sp", "test.sp", 1, Knowledge.Yes),
            ],
            ResistanceNeeded = ImmutableHashSet.Create(Element.Poison),
            InVerifiedCombat = true,
        };
        Assert.Equal(ActionKind.HealthPotion, PotionPlanner.Plan(snapshot, new()).Kind);

        snapshot = snapshot with { Health = new(100, 100) };
        Assert.Equal(ActionKind.ResistancePotion, PotionPlanner.Plan(snapshot, new()).Kind);

        snapshot = snapshot with { ResistanceNeeded = ImmutableHashSet<Element>.Empty };
        Assert.Equal(ActionKind.StaminaPotion, PotionPlanner.Plan(snapshot, new()).Kind);
    }

    [Fact]
    public void Resistance_potions_can_be_turned_off()
    {
        var snapshot = Samples.WithResistances() with { ResistanceNeeded = ImmutableHashSet.Create(Element.Frost) };

        Assert.True(PotionPlanner.Plan(snapshot, new() { AutoResistanceEnabled = false }).IsNone);
    }

    [Fact]
    public void A_resistance_request_is_sent_with_its_inventory_position()
    {
        var snapshot = Samples.WithResistances() with { ResistanceNeeded = ImmutableHashSet.Create(Element.Frost) };
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);

        var decision = engine.Step(snapshot, Samples.Defaults, () => snapshot);

        Assert.Equal(ActionKind.ResistancePotion, decision.Kind);
        Assert.Equal(1, gateway.Sends);
        Assert.Equal((1, 2), (gateway.LastPotion!.X, gateway.LastPotion.Y));
    }

    // ---- Dodge ----

    [Fact]
    public void Dodge_wins_over_a_potion()
    {
        var snapshot = Samples.Snapshot() with { Threats = [Samples.Threat()], InVerifiedCombat = true };

        Assert.Equal(ActionKind.Dodge, Arbiter.Decide(snapshot, new(), new()).Kind);
    }

    [Fact]
    public void Without_stamina_to_dodge_a_useful_potion_is_allowed()
    {
        var snapshot = Samples.Snapshot() with
        {
            CanDodge = Knowledge.No,
            Health = new(100, 100),
            InVerifiedCombat = true,
            Threats = [Samples.Threat()]
        };

        Assert.Equal(ActionKind.StaminaPotion, Arbiter.Decide(snapshot, new(), new()).Kind);
    }

    [Fact]
    public void Impossible_or_expired_hit_windows_are_not_dodged()
    {
        // Hit window too long for the invincibility frames.
        var snapshot = Samples.Snapshot() with { Threats = [Samples.Threat() with { Late = 12 }] };
        Assert.True(DodgePlanner.Plan(snapshot, new()).IsNone);

        // Hit already in the past.
        snapshot = snapshot with { Threats = [Samples.Threat() with { Early = 9, Late = 9.1 }] };
        Assert.True(DodgePlanner.Plan(snapshot, new()).IsNone);
    }

    [Fact]
    public void A_future_dodge_keeps_the_window_free_for_itself()
    {
        var snapshot = Samples.Snapshot() with { Threats = [Samples.Threat() with { Early = 11, Late = 11.1 }] };

        var decision = Arbiter.Decide(snapshot, new(), new());

        Assert.Equal("WaitForDodge", decision.Reason);
        Assert.True(decision.Target > snapshot.SimTime);
    }

    [Fact]
    public void Uncalibrated_threats_and_unsafe_paths_are_not_dodged()
    {
        var snapshot = Samples.Snapshot() with { Threats = [Samples.Threat() with { Verified = false }] };
        Assert.True(DodgePlanner.Plan(snapshot, new()).IsNone);

        snapshot = snapshot with { Threats = [Samples.Threat()], Directions = [new(Direction.Left, Knowledge.Unknown, 0, 0)] };
        Assert.True(DodgePlanner.Plan(snapshot, new()).IsNone);
    }

    [Fact]
    public void Direction_ties_are_broken_in_a_stable_order()
    {
        var snapshot = Samples.Snapshot() with
        {
            Threats = [Samples.Threat()],
            Directions =
            [
                new(Direction.Forward, Knowledge.Yes, 0, 0),
                new(Direction.Right, Knowledge.Yes, 0, 0),
                new(Direction.Left, Knowledge.Yes, 0, 0),
            ]
        };

        Assert.Equal(Direction.Left, DodgePlanner.Plan(snapshot, new()).Direction);
    }

    // ---- Threats and prediction ----

    [Fact]
    public void Same_hit_is_tracked_once_and_old_epochs_are_dropped()
    {
        var tracker = new ThreatTracker();
        tracker.Add(Samples.Threat());
        tracker.Add(Samples.Threat());
        tracker.Add(Samples.Threat(hit: 1));

        Assert.Equal(2, tracker.Capture(epoch: 1, now: 10).Length);
        Assert.Empty(tracker.Capture(epoch: 2, now: 10));
    }

    [Fact]
    public void Straight_projectile_contact_time()
    {
        Assert.Equal(4d, ProjectilePrediction.Linear(new(5, 0, 0), new(-1, 0, 0), 1, 10));
        Assert.Null(ProjectilePrediction.Linear(new(5, 0, 0), new(0, 1, 0), 1, 10)); // passes by
        Assert.Null(ProjectilePrediction.Linear(new(5, 0, 0), new(0, 0, 0), 1, 10)); // not moving
        Assert.Equal(0d, ProjectilePrediction.Linear(new(.5, 0, 0), new(0, 0, 0), 1, 10)); // already touching
        Assert.Null(ProjectilePrediction.Linear(new(double.NaN, 0, 0), new(), 1, 10));
    }

    [Fact]
    public void Falling_projectile_contact_time()
    {
        // Dropped from 5 m with gravity 10: reaches 1 m (the sphere) after sqrt(0.8) = 0.894 s.
        var hit = ProjectilePrediction.Ballistic(new(0, 5, 0), new(), new(0, -10, 0), 1, 2);
        Assert.NotNull(hit);
        Assert.InRange(hit.Value, .89, .90);

        Assert.Null(ProjectilePrediction.Ballistic(new(5, 5, 0), new(), new(0, -10, 0), 1, 2));
    }

    // ---- Safety of execution ----

    [Theory]
    [InlineData("manual")]
    [InlineData("epoch")]
    [InlineData("slot")]
    [InlineData("effects")]
    [InlineData("revision")]
    [InlineData("health")]
    public void Nothing_is_sent_if_the_game_changed_before_commit(string change)
    {
        var snapshot = Samples.Snapshot();
        var atCommit = change switch
        {
            "manual" => snapshot with { ManualOverride = Knowledge.Yes },
            "epoch" => snapshot with { Epoch = 2 },
            "slot" => snapshot with { Inventory = [new(0, 0, "different", "test.hp", 2, Knowledge.Yes)] },
            "effects" => snapshot with { EffectsKnown = false },
            "revision" => snapshot with { Revision = new(1, 2, 3, 4) },
            _ => snapshot with { Health = new(90, 100) },
        };
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);

        Assert.True(engine.Step(snapshot, Samples.Defaults, () => atCommit).IsNone);
        Assert.Equal(0, gateway.Sends);
        Assert.True(gateway.Releases > 0);
    }

    [Fact]
    public void A_failing_commit_capture_sends_nothing()
    {
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);

        engine.Step(Samples.Snapshot(), Samples.Defaults, () => throw new InvalidOperationException());

        Assert.Equal(0, gateway.Sends);
        Assert.False(engine.Ledger.IsBusy);
        Assert.True(gateway.Releases > 0);
    }

    [Fact]
    public void A_gateway_exception_is_never_retried_blindly()
    {
        var snapshot = Samples.Snapshot();
        var gateway = new FakeGateway { Throw = true };
        var engine = new AssistantEngine(gateway);

        engine.Step(snapshot, Samples.Defaults, () => snapshot);
        Assert.Equal(TransactionState.Unknown, engine.Ledger.State);

        for (int cycle = 2; cycle < 20; cycle++)
        {
            var next = snapshot with { Cycle = cycle, MonotonicTime = 100 + cycle };
            engine.Ledger.Tick(next.MonotonicTime, Knowledge.Yes, Samples.Defaults);
            engine.Step(next, Samples.Defaults, () => next);
        }

        Assert.Equal(1, gateway.Sends);
        Assert.True(gateway.Releases > 0);
    }

    [Fact]
    public void Timeout_then_late_confirmation_settles_once()
    {
        var snapshot = Samples.Snapshot();
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);
        engine.Step(snapshot, Samples.Defaults, () => snapshot);
        var id = engine.Ledger.Id!.Value;

        engine.Ledger.Tick(22, Knowledge.Yes, Samples.Defaults);
        Assert.Equal(TransactionState.Unknown, engine.Ledger.State);

        engine.Ledger.Observe(new(9, 1), true, 22, Samples.Defaults); // someone else's request: ignored
        Assert.Equal(TransactionState.Unknown, engine.Ledger.State);

        engine.Ledger.Observe(id, true, 23, Samples.Defaults);
        engine.Ledger.Observe(id, false, 24, Samples.Defaults); // duplicate: ignored
        Assert.Equal(TransactionState.Confirmed, engine.Ledger.State);

        engine.Ledger.Tick(23.1, Knowledge.Yes, Samples.Defaults);
        Assert.True(engine.Ledger.IsBusy); // still within the separation time

        engine.Ledger.Tick(24, Knowledge.Yes, Samples.Defaults);
        Assert.False(engine.Ledger.IsBusy);
    }

    [Fact]
    public void Blocked_input_or_incomplete_coverage_stops_actions()
    {
        var snapshot = Samples.Snapshot() with { ContextAllowed = Knowledge.No };
        Assert.True(Arbiter.Decide(snapshot, new(), new()).IsNone);

        var tracker = new ThreatTracker(capacity: 1);
        tracker.Add(Samples.Threat());
        tracker.Add(Samples.Threat(hit: 1));
        Assert.False(tracker.CoverageComplete);

        snapshot = Samples.Snapshot() with { CoverageComplete = tracker.CoverageComplete };
        Assert.True(Arbiter.Decide(snapshot, new(), new()).IsNone);
    }

    [Fact]
    public void An_older_epoch_cannot_act_again()
    {
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);
        var current = Samples.Snapshot() with { Epoch = 2 };
        engine.Step(current, new(), () => current);
        int sendsBefore = gateway.Sends;

        var old = Samples.Snapshot() with { Cycle = 100 };

        Assert.Equal("StaleEpoch", engine.Step(old, Samples.Defaults, () => old).Reason);
        Assert.Equal(sendsBefore, gateway.Sends);
    }


    [Fact]
    public void The_same_cycle_never_sends_twice()
    {
        var snapshot = Samples.Snapshot();
        var gateway = new FakeGateway { Result = Receipt.Rejected };
        var engine = new AssistantEngine(gateway);

        engine.Step(snapshot, Samples.Defaults, () => snapshot);
        engine.Ledger.Tick(30, Knowledge.Yes, Samples.Defaults);
        engine.Step(snapshot, Samples.Defaults, () => snapshot);

        Assert.Equal(1, gateway.Sends);
    }

    [Fact]
    public void Remote_or_unknown_players_never_act()
    {
        foreach (var state in new[] { Knowledge.No, Knowledge.Unknown })
            Assert.True(Arbiter.Decide(Samples.Snapshot() with { LocalControlled = state }, new(), new()).IsNone);
    }

    [Fact]
    public void Random_sequences_keep_one_request_at_a_time_with_unique_ids()
    {
        var random = new Random(8128);
        var gateway = new FakeGateway();
        var engine = new AssistantEngine(gateway);
        long epoch = 1;

        for (int i = 1; i <= 3000; i++)
        {
            if (i % 137 == 0)
                epoch++;

            var snapshot = Samples.Snapshot() with
            {
                Epoch = epoch,
                Cycle = i,
                SimTime = i,
                MonotonicTime = i,
                ContextAllowed = random.Next(5) == 0 ? Knowledge.No : Knowledge.Yes,
            };
            if (engine.Ledger.Id is RequestId id && random.Next(4) == 0)
                engine.Ledger.Observe(id, random.Next(2) == 0, i, Samples.Defaults);
            engine.Ledger.Tick(i, Knowledge.Yes, Samples.Defaults);

            int sendsBefore = gateway.Sends;
            bool busy = engine.Ledger.IsBusy;
            long? pendingEpoch = engine.Ledger.Id?.Epoch;

            engine.Step(snapshot, Samples.Defaults, () => snapshot);

            Assert.InRange(gateway.Sends - sendsBefore, 0, 1);
            if (busy && pendingEpoch == epoch)
                Assert.Equal(sendsBefore, gateway.Sends);
        }

        Assert.Equal(gateway.Sends, gateway.Ids.Count);
    }
}
