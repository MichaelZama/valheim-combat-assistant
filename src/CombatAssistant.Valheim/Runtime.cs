using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using CombatAssistant.Core;
using CombatAssistant.Presentation;
using UnityEngine;

namespace CombatAssistant.Valheim;
using Settings = CombatAssistant.Core.Settings;

// Adapter + executor. Only this file and the hooks know Valheim types. All calls happen on the Unity main thread.
// The only two outputs are Player.Dodge(Vector3) (the request entry used by vanilla SetControls) and
// Humanoid.UseItem(inventory, item, true) (the entry used by right-clicking an item in the inventory).
// No writes to HP, stamina, timers, effects or input fields.
internal sealed class AssistantRuntime : IVanillaActionGateway
{
    private sealed class Pending
    {
        public Character? Attacker;
        public string Key = "";
        public double BaseTime, Expires;
        public bool Projectile, Matched, Excluded, Triggered;
        public bool Aimed = true;      // false: timing sample only, never counted for precision
        public bool Remote;            // attacker simulated by another client: start = replicated animation trigger
        // Melee hit volume (vanilla Attack.DoMeleeAttack: sphere casts of m_attackRayWidth over m_attackAngle up to m_attackRange).
        public float Reach, Height, HalfAngle, Width;
        public float RawDamage;        // vanilla pre-armor estimate (weapon x m_damageMultiplier x level factor)
        public bool Lethal;
        public bool Area;
        public Vector3 PlayerAtStart;  // projectile: player position used by the prediction
        public ThreatKey? Threat;
        public Threat? ThreatData;     // kept to re-add the threat when the player comes back into reach
        public bool ThreatActive, Reported;
        public string LastReason = "";
        public double ThreatEarly, ThreatMid;
    }

    private readonly GameBindings bindings;
    private readonly PluginConfig config;
    private readonly CalibrationStore calibration;
    private readonly OverlayController overlay;
    private readonly Telemetry telemetry;
    private readonly Action<string> log;
    private readonly AssistantEngine engine;
    private readonly ThreatTracker tracker;
    private readonly List<Pending> pending = new();
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private bool pendingOverflow;

    private Player? player;
    private long epoch, cycle, attackSequence, inputRevision, inventoryRevision, effectsRevision;
    private int inventorySignature, effectsSignature;
    private bool wasDead, wasTeleporting;
    private double lastManualDodge = -10, lastManualItemUse = -10, lastThreatTime = double.NaN;
    private bool manualIntentThisCycle;
    private Vector3 manualMove;

    // Gateway correlation
    private bool inGateway;
    private bool? consumeObserved;
    private double dodgeRequestAt = -1;
    private bool dodgeSeenSinceRequest;

    // Dodge calibration probe
    private bool wasInvincible, wasInDodge;
    private double invincibleStart, sampleLatency = double.NaN, sampleDuration = double.NaN, ownRequestAt = -1;
    private Vector3 dodgeStartPos;

    private ImmutableArray<PotionDefinition> catalog = ImmutableArray<PotionDefinition>.Empty;
    private Dictionary<string, SE_Stats> catalogEffects = new(StringComparer.Ordinal);
    private bool catalogKnown;

    // Heavy elemental hits taken recently: element -> time until which its resistance potion is still worth drinking.
    private readonly Dictionary<Element, double> resistanceNeededUntil = new();
    private string lastPotionsLog = "";

    public Settings CurrentSettings { get; private set; } = new();
    public Decision? LastDecision { get; private set; }
    private Decision? LastDecisionInFlight; // decision being executed, for the panel's "last action" line
    public WorldSnapshot? LastSnapshot { get; private set; }
    public string LastReason { get; private set; } = "Initializing";
    public bool ServiceAvailable => bindings.CoreReady;
    public bool CatalogKnown => catalogKnown;
    public string DodgeCalibration { get; private set; } = "";
    public int TrackedThreats { get; private set; }
    public long Requests { get; private set; }
    public bool ExternalSuspend { get; set; } // hold-to-suspend key

    public AssistantRuntime(GameBindings bindings, PluginConfig config, CalibrationStore calibration,
        OverlayController overlay, Telemetry telemetry, Action<string> log)
    {
        this.log = log;
        this.bindings = bindings; this.config = config; this.calibration = calibration; this.overlay = overlay; this.telemetry = telemetry;
        engine = new AssistantEngine(this);
        tracker = new ThreatTracker(Math.Max(1, config.MaxTrackedThreats.Value));
    }

    private double Sim => Time.timeAsDouble;
    private double Mono => clock.Elapsed.TotalSeconds;
    private static bool IsLocal(Character? c) => c is not null && Player.m_localPlayer is { } lp && ReferenceEquals(c, lp);

    // ---------------- lifecycle ----------------
    private void NewEpoch(string why)
    {
        epoch++;
        tracker.Reset();
        pending.Clear();
        pendingOverflow = false;
        dodgeRequestAt = -1;
        wasInvincible = wasInDodge = false;
        sampleLatency = sampleDuration = double.NaN;
        engine.Suspend();
        catalogKnown = false; // registry rebuilt lazily for the new scene/player
        resistanceNeededUntil.Clear();
        telemetry.Write("epoch", epoch, why);
    }

    private void TrackEpoch(Player p)
    {
        bool dead = p.IsDead(), teleporting = p.IsTeleporting();
        if (!ReferenceEquals(p, player)) { player = p; NewEpoch("PlayerChanged"); }
        else if (dead && !wasDead) NewEpoch("Death");
        else if (teleporting && !wasTeleporting) NewEpoch("Teleport");
        wasDead = dead; wasTeleporting = teleporting;
    }

    public void OnSceneChanged() { player = null; NewEpoch("Scene"); }
    public void OnConfigChanged() { engine.Suspend(); tracker.Reset(); pending.Clear(); catalogKnown = false; }
    public void Shutdown() { engine.Suspend(); calibration.SaveIfDirty(); }

    // ---------------- sensors (read-only) ----------------
    public void OnSetControlsPrefix(Player p, Vector3 movedir, bool jump, bool dodge)
    {
        if (!IsLocal(p)) return;
        manualIntentThisCycle = dodge || jump;
        if (manualIntentThisCycle) inputRevision++;
        // Same transform vanilla SetControls applies to movedir (see docs/game-updates.md).
        var look = p.GetLookDir(); look.y = 0; look.Normalize();
        manualMove = movedir.z * look + movedir.x * Vector3.Cross(Vector3.up, look);
    }

    public void OnDodgeRequested(Player p)
    {
        if (!IsLocal(p)) return;
        double now = Sim;
        // Latency sample only when vanilla UpdateDodge could start the dodge right away (same predicates as CanDodge,
        // minus stamina); otherwise the time spent in the vanilla queue would be measured as latency.
        bool immediate = !p.InDodge() && p.IsOnGround() && !p.InAttack() && !p.IsStaggering() && !p.IsEncumbered() && !(bindings.QueuedDodge(p) > 0);
        ownRequestAt = immediate ? now : -1;
        if (!inGateway) { lastManualDodge = now; inputRevision++; }
    }

    // Humanoid.UseItem prefix: the player used an item (hotbar key or right-click) by hand.
    public void OnUseItemPrefix(Humanoid user)
    {
        if (!IsLocal(user) || inGateway) return;
        lastManualItemUse = Sim;
        inputRevision++;
    }

    public void OnConsumePostfix(Player p, bool result)
    {
        if (!IsLocal(p)) return;
        if (inGateway) consumeObserved = result;
        else { lastManualItemUse = Sim; inputRevision++; }
    }

    private bool Hostile(Character? c) => c is not null && player is not null && !c.IsPlayer() && !c.IsDead() && BaseAI.IsEnemy(c, player);

    private static string PrefabOf(GameObject go)
    {
        var nview = go.GetComponent<ZNetView>();
        var zdo = nview != null && nview.IsValid() ? nview.GetZDO() : null;
        var prefab = zdo is not null && ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(zdo.GetPrefab()) : null;
        return prefab != null ? prefab.name : "";
    }

    /// <summary>
    /// Damage before armor, as vanilla Attack.ModifyDamage computes it:
    /// weapon damage x m_damageMultiplier x (1 + 0.5 x (level - 1)). Low-health multipliers are ignored.
    /// </summary>
    private static float EstimateRawDamage(Attack attack, Character character, ItemDrop.ItemData? weapon)
    {
        if (weapon is null)
            return 0;
        float levelFactor = 1f + Mathf.Max(0, character.GetLevel() - 1) * 0.5f;
        return weapon.GetDamage().GetTotalDamage() * Mathf.Max(1f, attack.m_damageMultiplier) * levelFactor;
    }

    private bool AddPending(Pending p)
    {
        if (pending.Count >= Math.Max(1, config.MaxQueuedEvents.Value)) { pendingOverflow = true; return false; }
        pending.Add(p);
        return true;
    }

    public void OnAttackStart(Attack attack, Humanoid character, ItemDrop.ItemData? startWeapon)
    {
        if (player is null || !Hostile(character)) return;
        if (attack.m_attackType is Attack.AttackType.Projectile or Attack.AttackType.TriggerProjectile or Attack.AttackType.None) return;
        var prefab = PrefabOf(character.gameObject);
        if (prefab.Length == 0) return;
        double now = Sim;
        var key = prefab + "|" + attack.m_attackAnimation;
        var width = attack.m_attackRayWidth + attack.m_attackRayWidthCharExtra + player.GetRadius();
        float raw = EstimateRawDamage(attack, character, startWeapon ?? character.GetCurrentWeapon());
        var entry = new Pending
        {
            RawDamage = raw,
            Attacker = character, Key = key, BaseTime = now, Expires = now + 4,
            Reach = attack.m_attackRange + width + 0.2f, Height = Mathf.Max(2f, attack.m_attackHeight + 1.5f),
            HalfAngle = attack.m_attackAngle * 0.5f, Width = width, Area = attack.m_attackType == Attack.AttackType.Area
        };
        if (!InReach(entry, now, now))
        {
            // Not aimed at the local player: still a timing sample (start -> trigger), never a precision attempt or a threat.
            entry.Aimed = false; entry.Excluded = true;
            AddPending(entry);
            return;
        }
        lastThreatTime = now;
        // The attempt is resolved at the trigger (in reach or not) and at the hit/expiry: see OnAttackTrigger/ExpirePending.
        if (!AddPending(entry)) return;
        if (calibration.TryWindow(key, out var profile))
        {
            var threatKey = new ThreatKey(epoch, character.GetZDOID().ToString(), 0, ++attackSequence, 0);
            entry.Threat = threatKey;
            entry.ThreatEarly = now + profile.Early;
            entry.ThreatMid = now + (profile.Early + profile.Late) / 2;
            entry.ThreatData = new Threat(threatKey, now + profile.Early, now + profile.Late, profile.Confidence, true, true, profile.Dodgeable);
            UpdateMeleeThreat(entry, now);
        }
    }

    public void OnProjectileSetup(Projectile projectile, Character owner, Vector3 velocity, HitData? hitData)
    {
        if (player is null || !Hostile(owner)) return;
        var prefab = PrefabOf(projectile.gameObject);
        if (prefab.Length == 0) return;
        var center = player.transform.position + Vector3.up * 1f;
        var r = projectile.transform.position - center;
        var v = velocity - player.GetVelocity();
        var radius = player.GetRadius() + projectile.m_rayRadius + 0.3;
        var hit = ProjectilePrediction.Ballistic(new Vector3d(r.x, r.y, r.z), new Vector3d(v.x, v.y, v.z), new Vector3d(0, -projectile.m_gravity, 0),
            radius, Math.Max(0.1, config.PredictionHorizon.Value));
        if (hit is null) return;
        double now = Sim, predicted = now + hit.Value;
        lastThreatTime = now;
        var key = "proj|" + prefab;
        var entry = new Pending { Attacker = owner, Key = key, BaseTime = predicted, Expires = predicted + 2, Projectile = true,
            PlayerAtStart = player.transform.position, RawDamage = hitData?.GetTotalDamage() ?? 0 };
        if (!AddPending(entry)) return;
        if (calibration.TryWindow(key, out var profile) && predicted + profile.Early >= now)
        {
            var threatKey = new ThreatKey(epoch, owner.GetZDOID().ToString(), 1, ++attackSequence, 0);
            entry.Threat = threatKey;
            entry.ThreatEarly = predicted + profile.Early;
            entry.Lethal = Severe(entry, out var why);
            if (entry.Lethal)
                LogDangerousHit(why, key, entry);
            tracker.Add(new Threat(threatKey, predicted + profile.Early, predicted + profile.Late,
                entry.Lethal ? 1.0 : profile.Confidence, Verified: true, Pve: true, Dodgeable: profile.Dodgeable && projectile.m_dodgeable));
        }
    }

    // Attack.OnAttackTrigger prefix: the animation "Hit" event, owner only. Vanilla returns without hitting when staggering.
    public void OnAttackTrigger(Humanoid? character)
    {
        if (player is null || character == null || character.IsStaggering()) return;
        double now = Sim;
        Pending? latest = null;
        foreach (var p in pending)
        {
            bool sameAttacker = !p.Projectile && !p.Triggered && ReferenceEquals(p.Attacker, character);
            if (sameAttacker && p.BaseTime <= now && (latest is null || p.BaseTime > latest.BaseTime))
                latest = p;
        }
        if (latest is null) return;
        latest.Triggered = true; // first trigger only: later triggers of a multi-hit animation are not the first impact
        calibration.RecordTiming(latest.Key, (float)(now - latest.BaseTime));
        // Out of the attack volume at the moment vanilla computes the hit: a miss would say nothing about the attack.
        if (latest.Aimed && !InReach(latest, now, now)) latest.Excluded = true;
    }

    public void OnLocalDamage(Character victim, HitData hit)
    {
        if (!IsLocal(victim) || hit is null) return;
        healthBeforeAnyHit = victim.GetHealth();
        var attacker = hit.GetAttacker();
        if (attacker is null || attacker.IsPlayer()) return;
        double now = Sim;
        lastThreatTime = now;
        NoteElementalHit(victim, hit, now);
        Pending? best = null;
        foreach (var p in pending)
        {
            if (p.Matched || !ReferenceEquals(p.Attacker, attacker)) continue;
            bool fits = p.Projectile ? Math.Abs(now - p.BaseTime) <= 2 : now >= p.BaseTime && now - p.BaseTime <= 4;
            if (fits && (best is null || p.BaseTime < best.BaseTime)) best = p;
        }
        if (best is null)
        {
            if (!attacker.IsOwner() && now - lastUnseenLog > 10)
            {
                lastUnseenLog = now;
                log($"Hit by {PrefabOf(attacker.gameObject)} without a prediction: enemy simulated by another client, attack not recognised.");
            }
            return;
        }
        best.Matched = true;
        damageKey = best.Key;
        healthBeforeHit = victim.GetHealth();
        if (best.Remote)
        {
            if (calibration.Median(best.Key) is double median) calibration.RecordNetwork((float)(now - best.BaseTime - median));
        }
        else
        {
            if (best.Projectile) calibration.RecordTiming(best.Key, (float)(now - best.BaseTime));
            if (best.Aimed && (!best.Projectile || !best.Excluded)) { calibration.RecordStart(best.Key); calibration.RecordHit(best.Key, hit.m_dodgeable); }
        }
        telemetry.Write("hit", epoch, best.Key, now - best.BaseTime, victim.IsDodgeInvincible());
    }

    /// <summary>
    /// A creature hit whose fire, frost or poison part alone takes at least HeavyElementalFraction of max health
    /// (after the player's current resistances) asks for the matching resistance potion. Dodged hits do not count.
    /// </summary>
    private void NoteElementalHit(Character victim, HitData hit, double now)
    {
        if (!config.ResistanceEnabled.Value || (hit.m_dodgeable && victim.IsDodgeInvincible()))
            return;
        float maxHealth = victim.GetMaxHealth();
        float fraction = config.HeavyElementalFraction.Value;
        if (maxHealth <= 0 || fraction <= 0 || fraction > 1)
            return;

        var modifiers = victim.GetDamageModifiers(null);
        var parts = new[]
        {
            (Element.Fire, HitData.DamageType.Fire, hit.m_damage.m_fire),
            (Element.Frost, HitData.DamageType.Frost, hit.m_damage.m_frost),
            (Element.Poison, HitData.DamageType.Poison, hit.m_damage.m_poison),
        };
        foreach (var (element, type, raw) in parts)
        {
            float effective = raw * DamageMultiplier(modifiers.GetModifier(type));
            if (effective < fraction * maxHealth)
                continue;
            resistanceNeededUntil[element] = now + Math.Max(0.5f, config.ResistanceWindowSeconds.Value);
            log($"Heavy {element} hit: {effective:0} of {maxHealth:0} max HP -> {element} resistance potion wanted");
        }
    }

    /// <summary>Damage multiplier of a resistance level, as in vanilla HitData.ApplyModifier.</summary>
    private static float DamageMultiplier(HitData.DamageModifier modifier) => modifier switch
    {
        HitData.DamageModifier.SlightlyResistant => 0.75f,
        HitData.DamageModifier.Resistant => 0.5f,
        HitData.DamageModifier.VeryResistant => 0.25f,
        HitData.DamageModifier.SlightlyWeak => 1.25f,
        HitData.DamageModifier.Weak => 1.5f,
        HitData.DamageModifier.VeryWeak => 2f,
        HitData.DamageModifier.Immune or HitData.DamageModifier.Ignore => 0f,
        _ => 1f,
    };

    private ImmutableHashSet<Element> ResistanceNeeds(double now) => resistanceNeededUntil
        .Where(need => need.Value > now)
        .Select(need => need.Key)
        .ToImmutableHashSet();

    private string? damageKey;
    private float healthBeforeHit;
    private float healthBeforeAnyHit = float.NaN;
    private double lastHitTime = double.NaN; // last real health loss from a hit: gates health/stamina potions
    private double lastUnseenLog = -100;

    // ---- remote attackers: replicated animation trigger (ZSyncAnimation.RPC_SetTrigger runs on every client) ----
    private readonly Dictionary<string, Attack?> attackTemplates = new(StringComparer.Ordinal);

    // Attack definition from the creature prefab's default/random items (static data, identical on every client).
    private Attack? FindTemplate(string prefab, string trigger, out ItemDrop.ItemData? item)
    {
        item = null;
        var cacheKey = prefab + "\n" + trigger;
        if (attackTemplates.TryGetValue(cacheKey, out var cached) && cached is null) return null;
        var go = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(prefab) : null;
        var humanoid = go != null ? go.GetComponent<Humanoid>() : null;
        if (humanoid == null) { attackTemplates[cacheKey] = null; return null; }
        var items = new List<GameObject>();
        if (humanoid.m_defaultItems is not null) items.AddRange(humanoid.m_defaultItems);
        if (humanoid.m_randomWeapon is not null) items.AddRange(humanoid.m_randomWeapon);
        if (humanoid.m_randomSets is not null) foreach (var set in humanoid.m_randomSets) if (set?.m_items is not null) items.AddRange(set.m_items);
        Attack? best = null;
        foreach (var g in items)
        {
            var drop = g != null ? g.GetComponent<ItemDrop>() : null;
            var shared = drop != null ? drop.m_itemData?.m_shared : null;
            if (shared is null) continue;
            foreach (var a in new[] { shared.m_attack, shared.m_secondaryAttack })
            {
                if (a is null || string.IsNullOrEmpty(a.m_attackAnimation) || !trigger.StartsWith(a.m_attackAnimation, StringComparison.Ordinal)) continue;
                if (best is null || a.m_attackAnimation.Length > best.m_attackAnimation.Length) { best = a; item = drop!.m_itemData; }
            }
        }
        attackTemplates[cacheKey] = best;
        return best;
    }

    public void OnAnimationTrigger(ZSyncAnimation zanim, string trigger)
    {
        if (player is null || string.IsNullOrEmpty(trigger)) return;
        var character = zanim.GetComponent<Humanoid>();
        if (character == null || character.IsOwner() || !Hostile(character)) return; // owned attackers use Attack.Start
        var prefab = PrefabOf(character.gameObject);
        if (prefab.Length == 0) return;
        var attack = FindTemplate(prefab, trigger, out var item);
        if (attack is null || attack.m_attackType is Attack.AttackType.Projectile or Attack.AttackType.TriggerProjectile or Attack.AttackType.None) return;
        double now = Sim;
        var key = prefab + "|" + attack.m_attackAnimation;
        var width = attack.m_attackRayWidth + attack.m_attackRayWidthCharExtra + player.GetRadius();
        float raw = EstimateRawDamage(attack, character, item);
        var entry = new Pending
        {
            Remote = true, Excluded = true, RawDamage = raw,
            Attacker = character, Key = key, BaseTime = now, Expires = now + 4,
            Reach = attack.m_attackRange + width + 0.4f, Height = Mathf.Max(2f, attack.m_attackHeight + 1.5f),
            HalfAngle = attack.m_attackAngle * 0.5f, Width = width + 0.2f, Area = attack.m_attackType == Attack.AttackType.Area
        };
        if (!InReach(entry, now, now)) return;
        lastThreatTime = now;
        if (!AddPending(entry)) return;
        if (calibration.TryWindow(key, out var profile) && calibration.TryNetwork(out var netEarly, out var netLate))
        {
            var threatKey = new ThreatKey(epoch, character.GetZDOID().ToString(), 2, ++attackSequence, 0);
            entry.Threat = threatKey;
            entry.ThreatEarly = now + profile.Early + netEarly;
            entry.ThreatMid = now + (profile.Early + netEarly + profile.Late + netLate) / 2;
            entry.ThreatData = new Threat(threatKey, entry.ThreatEarly, now + profile.Late + netLate, profile.Confidence, true, true, profile.Dodgeable);
            UpdateMeleeThreat(entry, now);
        }
    }

    // Character.RPC_Damage postfix on the local player: HP actually lost from the attack matched in the prefix.
    public void OnLocalDamagePost(Character victim)
    {
        if (!IsLocal(victim)) return;
        if (!float.IsNaN(healthBeforeAnyHit) && healthBeforeAnyHit - victim.GetHealth() > 0) lastHitTime = Sim;
        healthBeforeAnyHit = float.NaN;
        if (damageKey is null) return;
        var lost = healthBeforeHit - victim.GetHealth();
        if (lost > 0) calibration.RecordDamage(damageKey, lost);
        damageKey = null;
    }

    private float EstimatedDamage(Pending p) => Mathf.Max(p.RawDamage, calibration.MaxDamage(p.Key));

    // Severity override: a hit predicted to land that could take all remaining HP (x1.25 margin) or at least
    // HeavyHitFraction of max HP is dodged even when the attack's precision is under MinConfidence.
    // Geometry and timing requirements are unchanged.
    private bool Severe(Pending p, out string why)
    {
        why = "";
        if (!config.LethalOverride.Value || player is null) return false;
        float est = EstimatedDamage(p);
        if (est <= 0) return false;
        if (est * 1.25f >= player.GetHealth()) { why = "possibly lethal"; return true; }
        float fraction = config.HeavyHitFraction.Value;
        if (fraction > 0 && fraction <= 1 && est >= fraction * player.GetMaxHealth()) { why = "heavy"; return true; }
        return false;
    }

    private void LogDangerousHit(string why, string attackKey, Pending p)
    {
        if (player is null)
            return;
        log($"Incoming {why} hit: {attackKey} (estimated {EstimatedDamage(p):0} damage, " +
            $"HP {player.GetHealth():0}/{player.GetMaxHealth():0}) -> dodging even below the precision threshold");
    }

    // Would this melee attack reach the local player at time `at`? Player extrapolated with its current velocity
    // (max 1 s), attacker with its current position and facing (attackers turn toward the target during the swing).
    private bool InReach(Pending p, double at, double now)
    {
        if (player is null || p.Attacker == null) return false;
        var target = player.transform.position + player.GetVelocity() * (float)Math.Max(0, Math.Min(1, at - now));
        var d = target - p.Attacker.transform.position;
        if (Mathf.Abs(d.y) > p.Height) return false;
        d.y = 0;
        float dist = d.magnitude;
        if (dist > p.Reach) return false;
        if (p.Area || dist < 0.5f) return true;
        var f = p.Attacker.transform.forward; f.y = 0;
        float slack = Mathf.Rad2Deg * Mathf.Atan2(p.Width, Mathf.Max(dist, 0.1f)) + 5f;
        return Vector3.Angle(f, d) <= p.HalfAngle + slack;
    }

    // Only attacks predicted to reach the player at impact are dodge candidates; re-evaluated every input cycle.
    private void UpdateMeleeThreat(Pending p, double now)
    {
        if (p.ThreatData is null || now >= p.ThreatEarly) return;
        bool reach = InReach(p, p.ThreatMid, now);
        string why = "";
        bool lethal = reach && Severe(p, out why);
        if (lethal && !p.Lethal && player is not null)
            LogDangerousHit(why, p.Key, p);
        bool changed = lethal != p.Lethal;
        p.Lethal = lethal;
        if (reach && (!p.ThreatActive || changed))
        {
            tracker.Add(lethal ? p.ThreatData with { Confidence = 1.0 } : p.ThreatData);
            p.ThreatActive = true;
        }
        else if (!reach && p.ThreatActive) { tracker.Invalidate(p.ThreatData.Key); p.ThreatActive = false; }
    }

    private void ExpirePending(double now)
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var p = pending[i];
            bool attackerGone = p.Attacker == null || p.Attacker.IsDead();
            // A miss caused by the player leaving the attack (moving out of reach / off the predicted path) says nothing
            // about the attack's hit rate: such attempts are excluded instead of lowering the precision.
            if (!p.Matched && !p.Excluded && !attackerGone && player is not null)
            {
                if (p.Projectile && now <= p.BaseTime && Vector3.Distance(player.transform.position, p.PlayerAtStart) > 1.5f) p.Excluded = true;
                // Melee untriggered without a trigger is resolved on expiry; triggered ones were classified at the trigger.
                if (!p.Projectile && !p.Triggered && now > p.Expires) p.Excluded = true;
            }
            if (!p.Projectile && p.ThreatData is not null && !attackerGone) UpdateMeleeThreat(p, now);
            if (now > p.Expires && !p.Matched && !p.Excluded && !attackerGone) calibration.RecordStart(p.Key); // genuine miss
            // Interrupted melee (stagger, cancel, despawn) before the window invalidates the prediction.
            if (p.Threat is { } key && !p.Projectile && now < p.ThreatEarly && (attackerGone || (now - p.BaseTime > 0.25 && !p.Attacker!.InAttack())))
            { tracker.Invalidate(key); p.Threat = null; p.ThreatData = null; p.ThreatActive = false; }
            if (now > p.Expires || (attackerGone && p.Threat is null)) pending.RemoveAt(i);
        }
    }

    private void ProbeDodge(Player p, double now)
    {
        bool invincible = p.IsDodgeInvincible(), inDodge = p.InDodge();
        if (dodgeRequestAt >= 0 && (invincible || inDodge)) dodgeSeenSinceRequest = true;
        if (!wasInvincible && invincible)
        {
            invincibleStart = now;
            sampleLatency = ownRequestAt >= 0 ? now - ownRequestAt : double.NaN;
            ownRequestAt = -1;
            dodgeStartPos = p.transform.position;
        }
        if (wasInvincible && !invincible) sampleDuration = now - invincibleStart;
        if (wasInDodge && !inDodge)
        {
            var delta = p.transform.position - dodgeStartPos; delta.y = 0;
            if (!double.IsNaN(sampleLatency) && !double.IsNaN(sampleDuration)) calibration.RecordDodge((float)sampleLatency, (float)sampleDuration, delta.magnitude);
            sampleLatency = sampleDuration = double.NaN;
        }
        wasInvincible = invincible; wasInDodge = inDodge;
    }

    // Called every Update for probes that need frame resolution (calibration) and housekeeping.
    public void Tick()
    {
        var p = Player.m_localPlayer;
        if (p is null) return;
        try { ProbeDodge(p, Sim); }
        catch (Exception ex) { LastReason = "ProbeFault:" + ex.GetType().Name; }
    }

    // ---------------- catalog ----------------
    private void EnsureCatalog()
    {
        if (catalogKnown) return;
        var db = ObjectDB.instance;
        if (db == null || db.m_items is null || db.m_items.Count == 0) return;
        var whitelistText = config.PotionWhitelist.Value + (config.ResistanceEnabled.Value ? "," + config.ResistanceWhitelist.Value : "");
        var whitelist = new HashSet<string>(whitelistText.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0), StringComparer.Ordinal);
        var list = new List<PotionDefinition>();
        var effects = new Dictionary<string, SE_Stats>(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new List<string>();
        foreach (var go in db.m_items)
        {
            if (go == null || !whitelist.Contains(go.name)) continue;
            found.Add(go.name);
            var drop = go.GetComponent<ItemDrop>();
            var shared = drop != null ? drop.m_itemData?.m_shared : null;
            if (shared is null || shared.m_itemType != ItemDrop.ItemData.ItemType.Consumable || shared.m_food > 0)
            { skipped.Add($"{go.name}(type={shared?.m_itemType}, food={shared?.m_food})"); continue; }
            if (shared.m_consumeStatusEffect is not SE_Stats st)
            { skipped.Add($"{go.name}(effect={(shared.m_consumeStatusEffect == null ? "null" : shared.m_consumeStatusEffect.GetType().Name)})"); continue; }
            bool hp = st.m_healthUpFront > 0 || st.m_healthOverTime > 0;
            bool sp = st.m_staminaUpFront > 0 || st.m_staminaOverTime > 0;
            bool eitr = st.m_eitrUpFront > 0 || st.m_eitrOverTime > 0;
            var resisted = ResistedElements(st);
            bool resistance = !hp && !sp && !eitr && resisted.Count == 1;
            if (!resistance && (hp == sp || eitr))
            {
                skipped.Add($"{go.name}(hp={st.m_healthUpFront}+{st.m_healthOverTime}, "
                    + $"st={st.m_staminaUpFront}+{st.m_staminaOverTime}, eitr={st.m_eitrUpFront}+{st.m_eitrOverTime})");
                continue;
            }
            // Exactly the vanilla predicate of Player.CanConsumeItem: same effect hash or same effect category blocks.
            var blocking = new List<string> { "se:" + st.NameHash() };
            if (!string.IsNullOrEmpty(st.m_category)) blocking.Add("cat:" + st.m_category);
            var kind = resistance ? PotionKinds.ResistanceFor(resisted[0]) : hp ? PotionKind.Health : PotionKind.Stamina;
            // Size = total amount restored; resistance potions have no size (only one kind of each).
            double? useful = resistance ? null
                : hp ? st.m_healthUpFront + st.m_healthOverTime
                : st.m_staminaOverTimeIsFraction ? null : st.m_staminaUpFront + st.m_staminaOverTime;
            double upFront = hp ? st.m_healthUpFront : st.m_staminaUpFront;
            double? delay = resistance || upFront > 0 ? 0 : hp ? st.m_healthOverTimeDuration : st.m_staminaOverTimeDuration;
            var arr = ImmutableArray.Create(blocking.ToArray());
            list.Add(new PotionDefinition(go.name, kind, bindings.BuildKey, "vanilla Player.CanConsumeItem+ConsumeItem@" + bindings.Sha256.Substring(0, 16) + "; effect " + st.name,
                bindings.BuildAccepted, true, true, true, arr, arr, useful is > 0 ? useful : null, delay is >= 0 ? delay : null));
            effects[go.name] = st;
        }
        catalog = list.ToImmutableArray();
        catalogEffects = effects;
        catalogKnown = true;
        telemetry.Write("catalog", epoch, string.Join(",", list.Select(x => x.Prefab + ":" + x.Kind)));
        log($"Catalog ({db.m_items.Count} registry items): " + (list.Count == 0 ? "EMPTY" : string.Join(", ", list.Select(x => x.Prefab + "=" + x.Kind))) +
            (skipped.Count > 0 ? " | skipped: " + string.Join(", ", skipped) : "") +
            (whitelist.Except(found).Any() ? " | not in registry: " + string.Join(", ", whitelist.Except(found)) : ""));
    }

    /// <summary>Fire, frost and poison damage that this effect makes the player resistant to.</summary>
    private static List<Element> ResistedElements(SE_Stats effect)
    {
        var elements = new List<Element>();
        if (effect.m_mods is null)
            return elements;
        foreach (var mod in effect.m_mods)
        {
            if (DamageMultiplier(mod.m_modifier) >= 1f)
                continue;
            Element? element = mod.m_type switch
            {
                HitData.DamageType.Fire => Element.Fire,
                HitData.DamageType.Frost => Element.Frost,
                HitData.DamageType.Poison => Element.Poison,
                _ => null,
            };
            if (element is { } e && !elements.Contains(e))
                elements.Add(e);
        }
        return elements;
    }

    // ---------------- snapshot ----------------
    private static string Identity(ItemDrop.ItemData item) => RuntimeHelpers.GetHashCode(item).ToString("X8");

    private string ItemPrefab(ItemDrop.ItemData item)
    {
        if (item.m_dropPrefab != null) return item.m_dropPrefab.name;
        var db = ObjectDB.instance;
        var prefab = db != null ? db.GetItemPrefab(item.m_shared) : null;
        return prefab != null ? prefab.name : "";
    }

    private Recovery RecoveryFor(Player p, PotionKind kind, double current, double max, double threshold)
    {
        double pendingAmount = 0;
        foreach (var se in p.GetSEMan().GetStatusEffects())
        {
            if (se is not SE_Stats st) continue;
            double amount = kind == PotionKind.Health ? st.m_healthOverTime : st.m_staminaOverTime;
            double duration = kind == PotionKind.Health ? st.m_healthOverTimeDuration : st.m_staminaOverTimeDuration;
            if (amount <= 0) continue;
            if (duration <= 0) return Recovery.Unknown;
            if (kind == PotionKind.Stamina && st.m_staminaOverTimeIsFraction) amount *= max;
            double elapsed = st.GetDuration() - st.GetRemaningTime();
            pendingAmount += amount * Mathf.Clamp01((float)((duration - elapsed) / duration));
        }
        if (pendingAmount <= 0) return Recovery.None;
        return (current + pendingAmount) / max > threshold ? Recovery.Sufficient : Recovery.Insufficient;
    }

    private Vector3 WorldDirection(Player p, Direction d)
    {
        var f = p.transform.forward; f.y = 0;
        if (f.sqrMagnitude < 1e-4f) { f = p.GetLookDir(); f.y = 0; }
        if (f.sqrMagnitude < 1e-4f) f = Vector3.forward;
        f.Normalize();
        var right = Vector3.Cross(Vector3.up, f);
        return d switch { Direction.Forward => f, Direction.Back => -f, Direction.Left => -right, _ => right };
    }

    private ImmutableArray<DirectionCandidate> Directions(Player p, IReadOnlyList<Threat> threats)
    {
        var distance = calibration.DodgeDistance();
        bindings.RefreshMasks();
        var result = new List<DirectionCandidate>(4);
        foreach (Direction d in new[] { Direction.Left, Direction.Right, Direction.Back, Direction.Forward })
        {
            var dir = WorldDirection(p, d);
            if (distance is null || !bindings.PhysicsMasksKnown) { result.Add(new DirectionCandidate(d, Knowledge.Unknown, 0, 0)); continue; }
            float dist = (float)distance.Value + 0.3f, radius = p.GetRadius();
            var origin = p.transform.position;
            var p1 = origin + Vector3.up * (radius + 0.2f);
            var p2 = origin + Vector3.up * Mathf.Max(radius + 0.2f, 1.6f - radius);
            bool safe = !Physics.CapsuleCast(p1, p2, radius * 0.9f, dir, out _, dist, bindings.BlockedRayMask, QueryTriggerInteraction.Ignore);
            float waterLevel = ZoneSystem.instance != null ? ZoneSystem.instance.m_waterLevel : float.NegativeInfinity;
            for (float s = 0.5f; safe && s <= dist + 0.01f; s += 0.5f)
            {
                var probe = origin + dir * Mathf.Min(s, dist) + Vector3.up * 1.5f;
                if (!Physics.Raycast(probe, Vector3.down, out var ground, 4f, bindings.GroundRayMask, QueryTriggerInteraction.Ignore)) safe = false;
                else if (ground.point.y < origin.y - 1.2f) safe = false;          // drop / cliff
                else if (!p.IsSwimming() && ground.point.y < waterLevel - 0.3f) safe = false; // into water
            }
            var end = origin + dir * dist;
            double risk = 0;
            foreach (var other in Character.GetAllCharacters())
            {
                if (!Hostile(other)) continue;
                var gap = other.transform.position - end; gap.y = 0;
                risk += Math.Max(0, 4.0 - gap.magnitude);
            }
            var alignment = manualMove.sqrMagnitude > 0.01f ? Vector3.Dot(manualMove.normalized, dir) : 0;
            result.Add(new DirectionCandidate(d, safe ? Knowledge.Yes : Knowledge.No, risk, alignment));
        }
        return result.ToImmutableArray();
    }

    private static Knowledge K(bool v) => v ? Knowledge.Yes : Knowledge.No;

    private WorldSnapshot Capture(Player p, long cycleId)
    {
        double now = Sim, mono = Mono;
        EnsureCatalog();
        bool owner = p.IsOwner();
        bool takeInput = bindings.TakeInput is not null && bindings.TakeInput(p);
        bool context = takeInput && !p.IsAttached() && !p.InEmote() && p.GetDoodadController() == null && !p.InPlaceMode() &&
            !Hud.InRadial() && Application.isFocused && !ExternalSuspend && !p.IsTeleporting() && !p.InCutscene() && !p.IsDebugFlying();
        bool manual = manualIntentThisCycle || now - lastManualDodge < 0.3 || now - lastManualItemUse < 0.3;
        float queued = bindings.QueuedDodge(p);
        bool inDodge = p.InDodge();
        bool canDodge = bindings.DodgeStaminaUse is not null && !float.IsNaN(queued) && queued <= 0 && p.IsOnGround() && !p.IsDead() && !p.InAttack() &&
            !p.IsEncumbered() && !inDodge && !p.IsStaggering() && p.HaveStamina(bindings.DodgeStaminaUse(p));

        // Every stack in the inventory grid. Row 0, columns 0..7 are the hotbar keys 1..8.
        var inv = p.GetInventory();
        var items = new List<InventoryItem>();
        var potionsSeen = new List<string>();
        int signature = 17;
        foreach (var item in inv.GetAllItems())
        {
            if (item is null) continue;
            var prefab = ItemPrefab(item);
            if (prefab.Length == 0) continue;
            int x = item.m_gridPos.x, y = item.m_gridPos.y;
            bool inCatalog = catalogEffects.ContainsKey(prefab);
            bool consumable = item.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Consumable &&
                (Game.m_worldLevel <= 0 || item.m_worldLevel >= Game.m_worldLevel); // Humanoid.CanConsumeItem
            var id = Identity(item);
            items.Add(new InventoryItem(x, y, id, prefab, item.m_stack, K(consumable && inCatalog)));
            signature = signature * 31 + (x * 97 + y) * 7919 + id.GetHashCode() * 13 + item.m_stack;
            if (inCatalog) potionsSeen.Add($"{prefab}x{item.m_stack}@{x},{y}");
        }
        if (signature != inventorySignature)
        {
            inventorySignature = signature;
            inventoryRevision++;
            // Log only when the potions change, not on every item picked up.
            string potionsLog = potionsSeen.Count == 0 ? "none" : string.Join(" ", potionsSeen.OrderBy(x => x, StringComparer.Ordinal));
            if (potionsLog != lastPotionsLog)
            {
                lastPotionsLog = potionsLog;
                log("Potions in inventory: " + potionsLog);
            }
        }

        var effects = new List<string>();
        int effSig = 19;
        foreach (var se in p.GetSEMan().GetStatusEffects())
        {
            if (se == null) continue;
            effects.Add("se:" + se.NameHash());
            effSig = effSig * 31 + se.NameHash();
            if (!string.IsNullOrEmpty(se.m_category)) effects.Add("cat:" + se.m_category);
        }
        if (effSig != effectsSignature) { effectsSignature = effSig; effectsRevision++; }

        var threats = tracker.Capture(epoch, now);
        TrackedThreats = threats.Length;
        var timing = calibration.DodgeTiming(config.DodgeMargin.Value);
        double health = p.GetHealth(), maxHealth = p.GetMaxHealth(), stamina = p.GetStamina(), maxStamina = p.GetMaxStamina();
        var snapshot = new WorldSnapshot
        {
            Epoch = epoch, Cycle = cycleId, SimTime = now, MonotonicTime = mono, BuildKey = bindings.BuildKey,
            Revision = new Revision(epoch, inventoryRevision, effectsRevision, inputRevision),
            LocalControlled = K(owner && ReferenceEquals(Player.m_localPlayer, p) && !p.IsDead()),
            ContextAllowed = K(context),
            ManualOverride = K(manual),
            CanDodge = K(canDodge),
            PotionWindowSafe = K(!inDodge && !(queued > 0)),
            PotionCapability = bindings.CoreReady && catalogKnown,
            DodgeCapability = bindings.CoreReady && bindings.Dodge is not null && timing is not null && (!config.RequireVerifiedTimingProfile.Value || timing.Verified),
            CoverageComplete = tracker.CoverageComplete && !pendingOverflow,
            EffectsKnown = true,
            InVerifiedCombat = threats.Length > 0,
            LastVerifiedThreatTime = double.IsNaN(lastThreatTime) || lastThreatTime > now ? null : lastThreatTime,
            LastHitTime = double.IsNaN(lastHitTime) || lastHitTime > now ? null : lastHitTime,
            Health = new Resource(health, maxHealth),
            Stamina = new Resource(stamina, maxStamina),
            HealthRecovery = maxHealth > 0 ? RecoveryFor(p, PotionKind.Health, health, maxHealth, config.HealthThreshold.Value) : Recovery.Unknown,
            StaminaRecovery = maxStamina > 0 ? RecoveryFor(p, PotionKind.Stamina, stamina, maxStamina, config.StaminaThreshold.Value) : Recovery.Unknown,
            Inventory = items.ToImmutableArray(),
            ResistanceNeeded = ResistanceNeeds(now),
            ActiveEffects = effects.ToImmutableHashSet(),
            Catalog = catalog,
            Threats = threats.ToImmutableArray(),
            Directions = threats.Length > 0 ? Directions(p, threats) : ImmutableArray<DirectionCandidate>.Empty,
            Timing = timing
        };
        return overlay.ApplyContext(snapshot, K(bindings.CoreReady));
    }

    // ---------------- commit point: Player.SetControls postfix (FixedUpdate input phase) ----------------
    public void OnInputOpportunity(Player p, Settings settings)
    {
        if (!IsLocal(p)) return;
        CurrentSettings = settings;
        TrackEpoch(p);
        double now = Sim;
        ExpirePending(now);
        ReconcileDodge(p);
        var ready = bindings.QueuedDodge(p) <= 0 && !p.InDodge() ? Knowledge.Yes : Knowledge.No;
        engine.Ledger.Tick(Math.Max(Mono, engine.Ledger.LastMonotonicTime), ready, settings);
        long id = ++cycle;
        var snapshot = Capture(p, id);
        LastSnapshot = snapshot;
        LastDecisionInFlight = Arbiter.Decide(snapshot, settings, engine.Ledger);
        var decision = engine.Step(snapshot, settings, () => Capture(p, id));
        LastDecisionInFlight = null;
        manualIntentThisCycle = false;
        LastDecision = decision;
        ReportMissedThreats(decision, snapshot, now);
        if (decision.Reason != LastReason)
        {
            LastReason = decision.Reason;
            telemetry.Write("decision", epoch, decision.Kind.ToString(), decision.Reason, snapshot.Health.Current / Math.Max(1, snapshot.Health.Maximum),
                snapshot.Stamina.Current / Math.Max(1, snapshot.Stamina.Maximum), snapshot.Threats.Length);
        }
        if (engine.LastFault is { } fault) LastReason = fault;
    }

    private readonly HashSet<ThreatKey> dodgedThreats = new();

    // Diagnostics: an active threat whose window opened without a dodge is logged once with the last planner reason.
    private void ReportMissedThreats(Decision decision, WorldSnapshot snapshot, double now)
    {
        if (decision.Kind == ActionKind.Dodge && decision.Threat is { } dodged && decision.Target <= now) dodgedThreats.Add(dodged);
        foreach (var p in pending)
        {
            if (!p.ThreatActive || p.Reported || p.Threat is not { } key) continue;
            if (decision.Kind != ActionKind.Dodge || decision.Threat != key)
                p.LastReason = snapshot.ManualOverride == Knowledge.Yes ? "ManualOverride (input tuo)" :
                    snapshot.ContextAllowed != Knowledge.Yes ? "ContextBlocked" : snapshot.CanDodge != Knowledge.Yes ? "VanillaStateBlocked (attacking/airborne/stamina/stagger)" :
                    !snapshot.DodgeCapability ? "UnsupportedProfile" : decision.Reason;
            if (now < p.ThreatEarly) continue;
            p.Reported = true;
            if (dodgedThreats.Remove(key)) continue;
            log($"Not dodged: {p.Key}{(p.Lethal ? " (heavy/lethal)" : "")} - reason: {p.LastReason}");
        }
        if (dodgedThreats.Count > 64) dodgedThreats.Clear();
    }

    private void ReconcileDodge(Player p)
    {
        var ledger = engine.Ledger;
        if (ledger.Id is not { } id || ledger.Decision?.Kind != ActionKind.Dodge) return;
        if (ledger.State is not (TransactionState.Submitted or TransactionState.Unknown)) return;
        double mono = Math.Max(Mono, ledger.LastMonotonicTime);
        if (dodgeSeenSinceRequest) { ledger.Observe(id, true, mono, CurrentSettings); dodgeRequestAt = -1; telemetry.Write("confirmed", epoch, "Dodge"); }
        else if (bindings.QueuedDodge(p) <= 0 && !p.InDodge())
        {
            // Vanilla dropped the queued dodge without starting it: rejected.
            ledger.Observe(id, false, mono, CurrentSettings);
            dodgeRequestAt = -1;
            telemetry.Write("rejected", epoch, "Dodge");
        }
    }

    // ---------------- gateway: the only two outputs ----------------
    public Receipt RequestDodge(DodgeRequest request)
    {
        var p = player;
        if (p is null || bindings.Dodge is null || !IsLocal(p)) return Receipt.NotSubmitted;
        var dir = WorldDirection(p, request.Direction);
        dodgeRequestAt = Sim;
        dodgeSeenSinceRequest = false;
        inGateway = true;
        try { bindings.Dodge(p, dir); }
        finally { inGateway = false; }
        Requests++;
        if (LastDecisionInFlight is { } d1) NoteAction(d1);
        telemetry.Write("submitted", epoch, "Dodge", request.Direction.ToString(), request.Id.Sequence);
        // Vanilla Dodge() returns without queueing when encumbered: that is a certain rejection.
        return bindings.QueuedDodge(p) > 0 ? Receipt.Submitted : Receipt.Rejected;
    }

    public Receipt RequestPotion(PotionRequest request)
    {
        var p = player;
        if (p is null || !IsLocal(p) || request.X < 0 || request.Y < 0) return Receipt.NotSubmitted;
        var inventory = p.GetInventory();
        var item = inventory.GetItemAt(request.X, request.Y);
        // Only the exact stack the decision was made on: anything moved in between is not touched.
        if (item is null || Identity(item) != request.ItemIdentity || ItemPrefab(item) != request.Prefab) return Receipt.NotSubmitted;
        consumeObserved = null;
        inGateway = true;
        // Same call as right-clicking the item in the inventory. fromInventoryGui = true also skips vanilla's
        // "use it on what you are looking at" step, so a potion never ends up on an item stand or similar.
        try { p.UseItem(inventory, item, true); }
        finally { inGateway = false; }
        Requests++;
        if (LastDecisionInFlight is { } d2) NoteAction(d2);
        telemetry.Write("submitted", epoch, "Potion", request.Prefab, $"{request.X},{request.Y}", request.Id.Sequence);
        if (consumeObserved is bool consumed)
        {
            engine.Ledger.Observe(request.Id, consumed, Math.Max(Mono, engine.Ledger.LastMonotonicTime), CurrentSettings);
            telemetry.Write(consumed ? "confirmed" : "rejected", epoch, request.Prefab);
            if (consumed)
                ResistanceTaken(request.Prefab);
            return consumed ? Receipt.Submitted : Receipt.Rejected;
        }
        return Receipt.Rejected; // ConsumeItem was never reached: nothing was used.
    }

    /// <summary>A resistance potion was drunk: that element no longer asks for one.</summary>
    private void ResistanceTaken(string prefab)
    {
        var definition = catalog.FirstOrDefault(potion => potion.Prefab == prefab);
        if (definition is null || !PotionKinds.IsResistance(definition.Kind))
            return;
        foreach (Element element in PotionKinds.Elements)
            if (PotionKinds.ResistanceFor(element) == definition.Kind)
                resistanceNeededUntil.Remove(element);
    }

    // No synthetic input is ever injected (requests use the vanilla request entries directly), so nothing to release.
    public void ReleaseSyntheticContribution() { }

    public string CalibrationSummary()
    {
        var t = calibration.DodgeTiming(config.DodgeMargin.Value);
        return t is null ? $"dodge {calibration.DodgeSampleCount}/{calibration.MinSamples}" : $"dodge ok L={t.LatencyMin:0.00}-{t.LatencyMax:0.00}s i={t.IEnd:0.00}s";
    }

    public void Save() => calibration.SaveIfDirty();

    private string lastAction = "";
    private double lastActionAt = -100;

    private void NoteAction(Decision decision)
    {
        if (decision.Kind == ActionKind.Dodge)
        {
            var key = pending.FirstOrDefault(p => p.Threat == decision.Threat)?.Key ?? "";
            var sep = key.IndexOf('|');
            string attackerName = sep <= 0 ? "?" : key.StartsWith("proj|", StringComparison.Ordinal) ? key.Substring(5) : key.Substring(0, sep);
            lastAction = Ui.T("Schivato: ", "Dodged: ") + attackerName;
        }
        else lastAction = Ui.T("Pozione: ", "Potion: ") + (decision.Item?.Prefab ?? "?");
        lastActionAt = Sim;
    }

    // Third line of the compact panel: the single most useful thing to know right now.
    public string Hint(Settings settings, bool faulted)
    {
        if (faulted) return Ui.T("Disattivato per errori ripetuti (vedi log)", "Disabled after repeated errors (see log)");
        if (!bindings.CoreReady) return Ui.T("Versione di Valheim non verificata: nessuna azione", "Unverified Valheim version: no actions");
        if (!settings.Enabled) return Ui.T("Spento", "Off");
        if (Sim - lastActionAt < 4 && lastAction.Length > 0) return lastAction;
        if (calibration.DodgeTiming(config.DodgeMargin.Value) is null)
            return Ui.T($"Schiva a mano per calibrare: {Math.Min(calibration.DodgeSampleCount, calibration.MinSamples)}/{calibration.MinSamples}",
                $"Dodge manually to calibrate: {Math.Min(calibration.DodgeSampleCount, calibration.MinSamples)}/{calibration.MinSamples}");
        return TrackedThreats > 0 ? Ui.T($"Minacce previste: {TrackedThreats}", $"Predicted threats: {TrackedThreats}") : Ui.T("Pronto", "Ready");
    }

    // Human readable calibration progress, most recent attacks first.
    public List<string> CalibrationLines(int count)
    {
        var lines = new List<string>();
        var t = calibration.DodgeTiming(config.DodgeMargin.Value);
        int dodgeSamples = Math.Min(calibration.DodgeSampleCount, calibration.MinSamples);
        lines.Add(t is null
            ? Ui.T("Schivata", "Dodge") + $": {dodgeSamples}/{calibration.MinSamples}"
            : Ui.T("Schivata: pronta", "Dodge: ready"));
        lines.Add(Ui.T("Nemici di altri giocatori", "Other players' enemies") + ": " +
            (calibration.NetworkSamples >= calibration.MinSamples ? Ui.T("pronto", "ready") : $"{calibration.NetworkSamples}/{calibration.MinSamples}"));
        foreach (var (key, samples, hits, starts) in calibration.Recent(count + 1))
        {
            if (key == CalibrationStore.NetworkKey) continue;
            var sep = key.IndexOf('|');
            var name = key.StartsWith("proj|", StringComparison.Ordinal) ? key.Substring(5)
                : sep > 0 ? key.Substring(0, sep) + " " + key.Substring(sep + 1)
                : key;
            double rate = starts > 0 ? (double)hits / starts : 0;
            bool timing = calibration.TryWindow(key, out _);
            string state = !timing ? $"{Math.Min(samples, calibration.MinSamples)}/{calibration.MinSamples}" :
                starts < calibration.MinAttempts ? Ui.T("solo colpi pesanti", "heavy hits only") :
                rate >= config.MinConfidence.Value ? Ui.T("pronto", "ready") + $" {rate:P0}" : $"{rate:P0}, " + Ui.T("solo colpi pesanti", "heavy hits only");
            lines.Add(name + ": " + state);
        }
        if (lines.Count == 2) lines.Add(Ui.T("Nessun attacco nemico registrato", "No enemy attack recorded yet"));
        return lines;
    }
}
