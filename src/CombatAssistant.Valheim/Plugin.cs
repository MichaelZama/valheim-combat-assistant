using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using CombatAssistant.Core;
using CombatAssistant.Presentation;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CombatAssistant.Valheim;
using Settings = CombatAssistant.Core.Settings;

internal sealed class PluginConfig
{
    public ConfigEntry<bool> Enabled, DryRun, ShowOverlay, DodgeEnabled, PotionsEnabled, ResistanceEnabled, RequireVerifiedTimingProfile, TelemetryEnabled, LethalOverride;
    public ConfigEntry<string> Mode, PotionWhitelist, ResistanceWhitelist, AcceptedAssemblySha256, LogLevel;
    public ConfigEntry<KeyCode> ToggleKey, HoldToSuspendKey, OverlayKey;
    public ConfigEntry<float> HeavyHitFraction, HeavyElementalFraction, ResistanceWindowSeconds;
    public ConfigEntry<float> HealthThreshold, StaminaThreshold, CombatGrace, HotbarScan, RejectedRetry, ConfirmationTimeout,
        MinConfidence, PredictionHorizon, PostRequestSeparation, DodgeMargin, AttackWindowMargin, BroadPhase;
    public ConfigEntry<int> MaxTrackedThreats, MaxQueuedEvents, TelemetryMaxMegabytes, MinCalibrationSamples, MinPrecisionAttempts;

    public PluginConfig(ConfigFile c)
    {
        Enabled = c.Bind("General", "Enabled", true, "Master switch (also toggled in game with ToggleKey).");
        DryRun = c.Bind("General", "DryRun", true, "true = decisions are computed and shown, no action is ever sent. Set false only after observing DryRun.");
        Mode = c.Bind("General", "Mode", "Smart", "Only Smart is supported; any other value disables the assistant.");
        ToggleKey = c.Bind("General", "ToggleKey", KeyCode.F8, "Toggle Enabled in game.");
        HoldToSuspendKey = c.Bind("General", "HoldToSuspendKey", KeyCode.LeftAlt, "While held, no automatic action is planned.");
        OverlayKey = c.Bind("General", "OverlayKey", KeyCode.F9,
            "Open/close the panel menu (F10 dodge, F11 potions, F7 test mode on/off). Actions are paused while it is open.");
        ShowOverlay = c.Bind("General", "ShowOverlay", true, "Show the status panel.");
        HealthThreshold = c.Bind("Potions", "HealthThreshold", 0.30f,
            "Drink a health potion at or below this health ratio (current/max). Range 0-1; an invalid value disables potions.");
        StaminaThreshold = c.Bind("Potions", "StaminaThreshold", 0.25f, "Inclusive stamina ratio threshold. Range [0,1]; invalid disables potions.");
        CombatGrace = c.Bind("Potions", "CombatGraceSeconds", 3.0f, "Stamina potions only during a verified threat or this long after it.");
        HotbarScan = c.Bind("Potions", "HotbarScanSeconds", 0.20f, "Kept for compatibility: the hotbar is re-read on every input cycle and again at commit.");
        RejectedRetry = c.Bind("Potions", "RejectedRetrySeconds", 0.50f, "Backoff after a certain rejection.");
        ConfirmationTimeout = c.Bind("Potions", "ConfirmationTimeoutSeconds", 1.50f, "Unconfirmed request becomes Unknown (blocking), never retried blindly.");
        PotionsEnabled = c.Bind("Potions", "Enabled", true, "Automatic potions requested (toggle in overlay with F11).");
        PotionWhitelist = c.Bind("Potions", "Whitelist",
            "MeadHealthMinor,MeadHealthMedium,MeadHealthMajor,MeadHealthLingering,MeadStaminaMinor,MeadStaminaMedium,MeadStaminaLingering",
            "Canonical item prefabs that may be used. Each must also be a pure HP or pure stamina SE_Stats consumable in the registry.");
        ResistanceEnabled = c.Bind("Resistance", "Enabled", true,
            "Drink a fire, frost or poison resistance potion after a heavy hit of that element (needs potions enabled too).");
        ResistanceWhitelist = c.Bind("Resistance", "Whitelist", "BarleyWine,MeadFrostResist,MeadPoisonResist",
            "Resistance potions that may be used (item prefab names). Each must be a consumable that only gives fire, frost or poison resistance.");
        HeavyElementalFraction = c.Bind("Resistance", "HeavyHitFraction", 0.20f,
            "A hit counts as heavy when its fire, frost or poison part alone is at least this fraction of max health, after your current resistances.");
        ResistanceWindowSeconds = c.Bind("Resistance", "WindowSeconds", 10f,
            "For how long after such a hit the resistance potion is still worth drinking.");
        DodgeEnabled = c.Bind("Dodge", "Enabled", true, "Automatic dodge requested (toggle in overlay with F10).");
        MinConfidence = c.Bind("Dodge", "MinConfidence", 0.85f, "Minimum calibrated hit rate of an attack profile.");
        PredictionHorizon = c.Bind("Dodge", "PredictionHorizonSeconds", 1.20f, "Projectile prediction horizon.");
        PostRequestSeparation = c.Bind("Dodge", "PostRequestSeparationSeconds", 0.15f,
            "Pause after a confirmed action before the next one (not a vanilla cooldown).");
        RequireVerifiedTimingProfile = c.Bind("Dodge", "RequireVerifiedTimingProfile", true, "Dodge only with a calibrated timing profile.");
        DodgeMargin = c.Bind("Dodge", "TimingMarginSeconds", 0.02f,
            "Safety margin around the dodge invincibility window, in seconds.");
        AttackWindowMargin = c.Bind("Dodge", "AttackWindowMarginSeconds", 0.02f, "Widening of each calibrated attack window (p02..p98) on both sides.");
        MinCalibrationSamples = c.Bind("Dodge", "MinCalibrationSamples", 10, "Samples required before a dodge timing or attack profile is used.");
        LethalOverride = c.Bind("Dodge", "LethalOverride", true,
            "Dodge a hit predicted to land that is lethal (estimate x1.25 >= HP) or heavy (see HeavyHitFraction) "
            + "even when the attack's precision is below MinConfidence.");
        HeavyHitFraction = c.Bind("Dodge", "HeavyHitFraction", 0.20f,
            "A predicted hit whose estimated damage is at least this fraction of max HP counts as heavy. 0 disables.");
        MinPrecisionAttempts = c.Bind("Dodge", "MinPrecisionAttempts", 5,
            "Attempts aimed at you (hit or miss in reach) before an attack's precision is trusted. Minimum 3.");
        MaxTrackedThreats = c.Bind("Observation", "MaxTrackedThreats", 64, "Overflow marks coverage incomplete.");
        MaxQueuedEvents = c.Bind("Observation", "MaxQueuedEvents", 128, "Overflow marks coverage incomplete.");
        BroadPhase = c.Bind("Observation", "BroadPhaseSeconds", 0.10f, "Kept for compatibility: predictions are event driven.");
        LogLevel = c.Bind("Diagnostics", "LogLevel", "Info", "Info or Debug.");
        TelemetryEnabled = c.Bind("Diagnostics", "TelemetryEnabled", false, "Local JSONL in BepInEx/config/CombatAssistant (no network).");
        TelemetryMaxMegabytes = c.Bind("Diagnostics", "TelemetryMaxMegabytes", 20, "Rotation limit.");
        AcceptedAssemblySha256 = c.Bind("Compatibility", "AcceptedAssemblySha256", "",
            "Extra assembly_valheim.dll SHA-256 values accepted after repeating the checks in docs/game-updates.md. Comma separated.");
    }

    public bool KeysValid => ToggleKey.Value != HoldToSuspendKey.Value && ToggleKey.Value != OverlayKey.Value && OverlayKey.Value != HoldToSuspendKey.Value &&
        OverlayKey.Value != KeyCode.F10 && OverlayKey.Value != KeyCode.F11 && OverlayKey.Value != KeyCode.F7;
}

[BepInPlugin(PluginGuid, "Combat Assistant", "0.4.0")]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "combatassistant.valheim.client";
    internal static Plugin? Instance;
    private Harmony? harmony;
    private PluginConfig? cfg;
    private GameBindings? bindings;
    private AssistantRuntime? runtime;
    private OverlayController? overlay;
    private OverlayGui? gui;
    private Telemetry? telemetry;
    private float nextSave, nextFlush, nextCalibrationText;
    private List<string> calibrationText = new();
    private string hintText = "";
    private int faults;
    private bool faulted;

    private void Awake()
    {
        Instance = this;
        cfg = new PluginConfig(Config);
        var dataDir = Path.Combine(Paths.ConfigPath, "CombatAssistant");
        telemetry = new Telemetry(dataDir, cfg.TelemetryEnabled.Value, cfg.TelemetryMaxMegabytes.Value);
        overlay = new OverlayController(new OverlayPreferences(cfg.DodgeEnabled.Value, cfg.PotionsEnabled.Value));
        gui = new OverlayGui();
        bindings = GameBindings.Resolve(cfg.AcceptedAssemblySha256.Value.Split(','));
        Logger.LogInfo($"Build fingerprint sha256={bindings.Sha256} mvid={bindings.Mvid} accepted={bindings.BuildAccepted}");
        if (bindings.Missing.Count > 0) Logger.LogWarning("Unresolved bindings: " + string.Join(", ", bindings.Missing));
        if (!bindings.BuildAccepted)
            Logger.LogWarning("Unverified game build: no patches applied, no actions. "
                + "Repeat the checks in docs/game-updates.md and add the hash to [Compatibility].");
        var store = new CalibrationStore(Path.Combine(dataDir, "profiles"), string.IsNullOrEmpty(bindings.BuildKey) ? "unknown" : bindings.BuildKey)
        {
            MinSamples = Math.Max(10, cfg.MinCalibrationSamples.Value),
            MinAttempts = Math.Max(3, cfg.MinPrecisionAttempts.Value),
            MinConfidence = cfg.MinConfidence.Value,
            Margin = Math.Max(0, cfg.AttackWindowMargin.Value),
            Log = m => Logger.LogInfo(m),
        };
        runtime = new AssistantRuntime(bindings, cfg, store, overlay, telemetry, m => Logger.LogInfo(m));
        if (bindings.CoreReady) ApplyPatches();
        SceneManager.activeSceneChanged += OnSceneChanged;
        Config.SettingChanged += OnSettingChanged;
        string service = bindings.CoreReady ? "available" : "UNAVAILABLE";
        Logger.LogInfo($"Combat Assistant ready: service={service} DryRun={cfg.DryRun.Value} calibration={store.FilePath}");
    }

    private void ApplyPatches()
    {
        var b = bindings!;
        harmony = new Harmony(PluginGuid);
        void Patch(MethodInfo? target, string? prefix, string? postfix)
        {
            if (target is null) return;
            try
            {
                harmony!.Patch(target,
                    prefix is null ? null : new HarmonyMethod(typeof(Hooks).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix is null ? null : new HarmonyMethod(typeof(Hooks).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception ex) { Logger.LogWarning($"Patch {target.DeclaringType?.Name}.{target.Name} not applied: {ex.Message}"); }
        }
        // Read-only sensors: none returns false, none edits arguments, results or game state.
        Patch(b.SetControls, nameof(Hooks.SetControlsPrefix), nameof(Hooks.SetControlsPostfix));
        Patch(b.DodgeMethod, nameof(Hooks.DodgePrefix), null);
        Patch(b.UseItem, nameof(Hooks.UseItemPrefix), null);
        Patch(b.ConsumeItem, null, nameof(Hooks.ConsumePostfix));
        Patch(b.AttackStart, null, nameof(Hooks.AttackStartPostfix));
        Patch(b.AttackTrigger, nameof(Hooks.AttackTriggerPrefix), null);
        Patch(b.RpcSetTrigger, nameof(Hooks.RemoteTriggerPrefix), null);
        Patch(b.ProjectileSetup, null, nameof(Hooks.ProjectileSetupPostfix));
        Patch(b.RpcDamage, nameof(Hooks.RpcDamagePrefix), nameof(Hooks.RpcDamagePostfix));
        foreach (var m in new[] { b.SetControls, b.UseItem, b.ConsumeItem, b.DodgeMethod })
        {
            if (m is null) continue;
            var info = Harmony.GetPatchInfo(m);
            var others = info?.Owners.Where(o => o != PluginGuid).ToArray() ?? Array.Empty<string>();
            if (others.Length > 0)
                Logger.LogWarning($"Other patches on {m.DeclaringType?.Name}.{m.Name}: {string.Join(", ", others)} (compatibility not verified)");
        }
    }

    internal void Fault(string where, Exception ex)
    {
        if (faulted) return;
        if (++faults < 5) { Logger.LogWarning($"{where}: {ex.GetType().Name}: {ex.Message}"); return; }
        faulted = true;
        Logger.LogError($"Repeated plugin faults ({where}); removing Combat Assistant patches. Last: {ex}");
        runtime?.Shutdown();
        harmony?.UnpatchSelf();
    }

    internal Settings CurrentSettings()
    {
        var c = cfg!;
        return overlay!.ApplyPreferences(new Settings
        {
            Enabled = c.Enabled.Value && c.Mode.Value == "Smart" && c.KeysValid && !faulted,
            DryRun = c.DryRun.Value,
            HealthThreshold = c.HealthThreshold.Value,
            StaminaThreshold = c.StaminaThreshold.Value,
            CombatGrace = c.CombatGrace.Value,
            MinConfidence = c.MinConfidence.Value,
            ConfirmationTimeout = c.ConfirmationTimeout.Value,
            RejectedBackoff = c.RejectedRetry.Value,
            Separation = c.PostRequestSeparation.Value,
            AutoResistanceEnabled = c.ResistanceEnabled.Value,
        });
    }

    internal AssistantRuntime? Runtime => faulted ? null : runtime;

    private void OnSceneChanged(Scene from, Scene to) { try { runtime?.OnSceneChanged(); } catch (Exception ex) { Fault("Scene", ex); } }
    private void OnSettingChanged(object sender, SettingChangedEventArgs e)
    {
        try { runtime?.OnConfigChanged(); }
        catch (Exception ex) { Fault("Config", ex); }
    }

    private static bool KeyDown(KeyCode key) { try { return ZInput.GetKeyDown(key, false); } catch (Exception) { return false; } }
    private static bool Key(KeyCode key) { try { return ZInput.GetKey(key, false); } catch (Exception) { return false; } }

    private void Update()
    {
        if (runtime is null || cfg is null || overlay is null || faulted) return;
        try
        {
            overlay.SetForeground(Application.isFocused ? Knowledge.Yes : Knowledge.No);
            if (KeyDown(cfg.ToggleKey.Value))
            {
                cfg.Enabled.Value = !cfg.Enabled.Value;
                string state = !cfg.Enabled.Value ? "OFF" : cfg.DryRun.Value ? Ui.T("ON (prova)", "ON (test mode)") : "ON";
                Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, "Combat Assistant: " + state, 0, null, false);
            }
            if (KeyDown(cfg.OverlayKey.Value) && cfg.ShowOverlay.Value) overlay.ToggleInteraction();
            if (overlay.Interactive)
            {
                if (KeyDown(KeyCode.Escape)) overlay.CloseInteraction();
                if (KeyDown(KeyCode.F10) && overlay.ToggleDodge()) cfg.DodgeEnabled.Value = overlay.Preferences.DodgeEnabled;
                if (KeyDown(KeyCode.F11) && overlay.TogglePotions()) cfg.PotionsEnabled.Value = overlay.Preferences.PotionsEnabled;
                if (KeyDown(KeyCode.F7))
                {
                    // Explicit user choice, only reachable in edit mode; saved to the cfg like any other setting.
                    cfg.DryRun.Value = !cfg.DryRun.Value;
                    Logger.LogInfo("DryRun=" + cfg.DryRun.Value + " (toggled in game)");
                    string message = cfg.DryRun.Value
                        ? Ui.T("Combat Assistant: modalità prova (nessuna azione)", "Combat Assistant: test mode (no actions)")
                        : Ui.T("Combat Assistant: azioni attive", "Combat Assistant: actions enabled");
                    Player.m_localPlayer?.Message(MessageHud.MessageType.Center, message, 0, null, false);
                }
            }
            runtime.ExternalSuspend = Key(cfg.HoldToSuspendKey.Value);
            runtime.Tick();
            if (Time.unscaledTime > nextSave) { nextSave = Time.unscaledTime + 30; runtime.Save(); }
            if (Time.unscaledTime > nextFlush) { nextFlush = Time.unscaledTime + 5; telemetry?.Flush(); }
        }
        catch (Exception ex) { Fault("Update", ex); }
    }

    private void OnGUI()
    {
        if (runtime is null || cfg is null || overlay is null || gui is null || !cfg.ShowOverlay.Value || Player.m_localPlayer is null) return;
        try
        {
            Ui.Refresh();
            var settings = CurrentSettings();
            var view = overlay.Present(new OverlayObservation(runtime.LastSnapshot, runtime.LastSnapshot is null ? Knowledge.Unknown : Knowledge.Yes,
                runtime.CatalogKnown ? Knowledge.Yes : Knowledge.Unknown, runtime.ServiceAvailable ? Knowledge.Yes : Knowledge.No), settings);
            if (Time.unscaledTime >= nextCalibrationText)
            {
                nextCalibrationText = Time.unscaledTime + 0.5f;
                calibrationText = overlay.Interactive ? runtime.CalibrationLines(4) : new List<string>();
                hintText = runtime.Hint(settings, faulted);
            }
            gui.Draw(new PanelData(view, hintText, calibrationText, cfg.ToggleKey.Value.ToString(), cfg.OverlayKey.Value.ToString()));
        }
        catch (Exception ex) { Fault("OnGUI", ex); }
    }

    // Idempotent: removes only this plugin's patches and resources.
    private void OnDestroy()
    {
        SceneManager.activeSceneChanged -= OnSceneChanged;
        if (cfg is not null) Config.SettingChanged -= OnSettingChanged;
        try { runtime?.Shutdown(); } catch (Exception) { }
        harmony?.UnpatchSelf();
        harmony = null;
        telemetry?.Dispose();
        gui?.Dispose();
        Instance = null;
    }
}

// Thin Harmony entry points. Plugin exceptions are contained; game exceptions are never caught here because
// the original method is not invoked from these methods.
internal static class Hooks
{
    private static AssistantRuntime? R => Plugin.Instance?.Runtime;

    internal static void SetControlsPrefix(Player __instance, Vector3 movedir, bool jump, bool dodge)
    {
        try { R?.OnSetControlsPrefix(__instance, movedir, jump, dodge); } catch (Exception ex) { Plugin.Instance?.Fault("SetControlsPrefix", ex); }
    }
    internal static void SetControlsPostfix(Player __instance)
    {
        try { if (R is { } r && Plugin.Instance is { } p) r.OnInputOpportunity(__instance, p.CurrentSettings()); }
        catch (Exception ex) { Plugin.Instance?.Fault("Commit", ex); }
    }
    internal static void DodgePrefix(Player __instance)
    {
        try { R?.OnDodgeRequested(__instance); } catch (Exception ex) { Plugin.Instance?.Fault("DodgePrefix", ex); }
    }
    internal static void UseItemPrefix(Humanoid __instance)
    {
        try { R?.OnUseItemPrefix(__instance); } catch (Exception ex) { Plugin.Instance?.Fault("UseItemPrefix", ex); }
    }
    internal static void ConsumePostfix(Player __instance, bool __result)
    {
        try { R?.OnConsumePostfix(__instance, __result); } catch (Exception ex) { Plugin.Instance?.Fault("ConsumePostfix", ex); }
    }
    internal static void AttackStartPostfix(Attack __instance, Humanoid character, ItemDrop.ItemData weapon, bool __result)
    {
        try { if (__result) R?.OnAttackStart(__instance, character, weapon); } catch (Exception ex) { Plugin.Instance?.Fault("AttackStart", ex); }
    }
    internal static void RemoteTriggerPrefix(ZSyncAnimation __instance, string name)
    {
        try { R?.OnAnimationTrigger(__instance, name); } catch (Exception ex) { Plugin.Instance?.Fault("RemoteTrigger", ex); }
    }
    internal static void AttackTriggerPrefix(Humanoid ___m_character)
    {
        try { R?.OnAttackTrigger(___m_character); } catch (Exception ex) { Plugin.Instance?.Fault("AttackTrigger", ex); }
    }
    internal static void ProjectileSetupPostfix(Projectile __instance, Character owner, Vector3 velocity, HitData hitData)
    {
        try { R?.OnProjectileSetup(__instance, owner, velocity, hitData); } catch (Exception ex) { Plugin.Instance?.Fault("ProjectileSetup", ex); }
    }
    internal static void RpcDamagePostfix(Character __instance)
    {
        try { R?.OnLocalDamagePost(__instance); } catch (Exception ex) { Plugin.Instance?.Fault("RpcDamagePost", ex); }
    }
    internal static void RpcDamagePrefix(Character __instance, HitData hit)
    {
        try { R?.OnLocalDamage(__instance, hit); } catch (Exception ex) { Plugin.Instance?.Fault("RpcDamage", ex); }
    }
}
