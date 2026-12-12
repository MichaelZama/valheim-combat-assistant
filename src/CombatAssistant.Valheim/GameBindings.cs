using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using UnityEngine;

namespace CombatAssistant.Valheim;

/// <summary>
/// Finds, once at startup, the game methods and fields the plugin hooks or calls.
/// Every member is resolved by declaring type, exact parameter list, return type and static/instance kind:
/// no name-only fallback and no "first overload" guess. Anything missing disables the plugin instead of
/// risking the wrong method. See docs/game-updates.md.
/// </summary>
internal sealed class GameBindings
{
    // Fingerprint of the game build these bindings were checked against (Steam build 27032906, 2026-12-12).
    // Other builds are accepted only after repeating the checks in docs/game-updates.md and adding their hash
    // to [Compatibility] AcceptedAssemblySha256.
    public const string VerifiedSha256 = "9D03AE0E9A4C3C891EAB1A2981B8892D43A8C5654F272864276EBBB12D8CC25C";
    public const string VerifiedMvid = "b3cf4adf-0876-4019-8324-77f50fd4f5af";

    private const BindingFlags InstanceMember = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const BindingFlags StaticField = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    public string Sha256 { get; private set; } = "";
    public string Mvid { get; private set; } = "";

    /// <summary>Short id of the game build, used to keep calibration profiles per build.</summary>
    public string BuildKey { get; private set; } = "";

    public bool BuildAccepted { get; private set; }

    /// <summary>Members that could not be resolved. Any entry makes the plugin unavailable.</summary>
    public readonly List<string> Missing = new();

    public Action<Player, Vector3>? Dodge;                        // Player.Dodge(Vector3): the request entry used by SetControls
    public Func<Player, bool>? TakeInput;                         // Player.TakeInput(): vanilla UI/focus gate
    public Func<Player, float>? DodgeStaminaUse;                  // Player.GetDodgeStaminaUse()
    public AccessTools.FieldRef<Player, float>? QueuedDodgeTimer; // Player.m_queuedDodgeTimer (read only)

    // Hook targets.
    public MethodInfo? SetControls, UseItem, ConsumeItem, DodgeMethod, AttackStart, AttackTrigger,
        ProjectileSetup, RpcDamage, UpdateDodge, RpcSetTrigger;

    // Physics layers used to check that a dodge path is free.
    public int BlockedRayMask, GroundRayMask;
    public bool PhysicsMasksKnown;

    public bool CoreReady => Missing.Count == 0 && BuildAccepted;

    public static GameBindings Resolve(IEnumerable<string> acceptedHashes)
    {
        var bindings = new GameBindings();
        bindings.ReadFingerprint(acceptedHashes);

        MethodInfo? Method(Type type, string name, Type returnType, params Type[] parameters)
        {
            var method = type.GetMethod(name, InstanceMember, null, parameters, null);
            if (method is null || method.ReturnType != returnType || method.IsGenericMethod)
            {
                bindings.Missing.Add(type.Name + "." + name);
                return null;
            }
            return method;
        }

        bindings.SetControls = Method(typeof(Player), "SetControls", typeof(void),
            typeof(Vector3), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool),
            typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool));
        bindings.UseItem = Method(typeof(Humanoid), "UseItem", typeof(void), typeof(Inventory), typeof(ItemDrop.ItemData), typeof(bool));
        bindings.ConsumeItem = Method(typeof(Player), "ConsumeItem", typeof(bool), typeof(Inventory), typeof(ItemDrop.ItemData), typeof(bool));
        bindings.DodgeMethod = Method(typeof(Player), "Dodge", typeof(void), typeof(Vector3));
        bindings.UpdateDodge = Method(typeof(Player), "UpdateDodge", typeof(void), typeof(float));
        var takeInput = Method(typeof(Player), "TakeInput", typeof(bool));
        var staminaUse = Method(typeof(Player), "GetDodgeStaminaUse", typeof(float));

        bindings.AttackStart = Method(typeof(Attack), "Start", typeof(bool),
            typeof(Humanoid), typeof(Rigidbody), typeof(ZSyncAnimation), typeof(CharacterAnimEvent),
            typeof(VisEquipment), typeof(ItemDrop.ItemData), typeof(Attack), typeof(float), typeof(float));
        bindings.AttackTrigger = Method(typeof(Attack), "OnAttackTrigger", typeof(void));

        // The trigger hook reads the private Attack.m_character through Harmony field injection: require its exact type.
        if (typeof(Attack).GetField("m_character", InstanceMember)?.FieldType != typeof(Humanoid))
        {
            bindings.AttackTrigger = null;
            bindings.Missing.Add("Attack.m_character");
        }

        bindings.ProjectileSetup = Method(typeof(Projectile), "Setup", typeof(void),
            typeof(Character), typeof(Vector3), typeof(float), typeof(HitData), typeof(ItemDrop.ItemData), typeof(ItemDrop.ItemData));
        bindings.RpcSetTrigger = Method(typeof(ZSyncAnimation), "RPC_SetTrigger", typeof(void), typeof(long), typeof(string));
        bindings.RpcDamage = Method(typeof(Character), "RPC_Damage", typeof(void), typeof(long), typeof(HitData));

        var queued = typeof(Player).GetField("m_queuedDodgeTimer", InstanceMember);
        if (queued?.FieldType == typeof(float) && !queued.IsStatic)
            bindings.QueuedDodgeTimer = AccessTools.FieldRefAccess<Player, float>(queued);
        else
            bindings.Missing.Add("Player.m_queuedDodgeTimer");

        try
        {
            if (bindings.DodgeMethod is not null)
                bindings.Dodge = (Action<Player, Vector3>)Delegate.CreateDelegate(typeof(Action<Player, Vector3>), bindings.DodgeMethod);
            if (takeInput is not null)
                bindings.TakeInput = (Func<Player, bool>)Delegate.CreateDelegate(typeof(Func<Player, bool>), takeInput);
            if (staminaUse is not null)
                bindings.DodgeStaminaUse = (Func<Player, float>)Delegate.CreateDelegate(typeof(Func<Player, float>), staminaUse);
        }
        catch (ArgumentException ex) { bindings.Missing.Add("delegate:" + ex.Message); }

        // Physics masks are optional: without them direction safety stays Unknown and dodge stays unavailable.
        bindings.RefreshMasks();
        return bindings;
    }

    /// <summary>Hashes the loaded game assembly and decides whether this build is accepted.</summary>
    private void ReadFingerprint(IEnumerable<string> acceptedHashes)
    {
        var assembly = typeof(Player).Assembly;
        try
        {
            using var sha = SHA256.Create();
            using var file = File.OpenRead(assembly.Location);
            Sha256 = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            Mvid = assembly.ManifestModule.ModuleVersionId.ToString();
        }
        catch (Exception ex) { Missing.Add("fingerprint:" + ex.GetType().Name); }

        BuildKey = Sha256.Length >= 16 ? "valheim-" + Sha256.Substring(0, 16) : "";

        var accepted = new HashSet<string>(acceptedHashes
            .Select(hash => hash.Trim().ToUpperInvariant())
            .Where(hash => hash.Length == 64)) { VerifiedSha256 };
        BuildAccepted = accepted.Contains(Sha256) && (Sha256 != VerifiedSha256 || Mvid == VerifiedMvid);
    }

    /// <summary>The game fills these masks after the first Character wakes up, so they are read lazily.</summary>
    public void RefreshMasks()
    {
        if (PhysicsMasksKnown)
            return;
        var blocked = typeof(Character).GetField("s_blockedRayMask", StaticField);
        var ground = typeof(Character).GetField("s_groundRayMask", StaticField);
        if (blocked?.FieldType != typeof(int) || ground?.FieldType != typeof(int))
            return;
        BlockedRayMask = (int)blocked.GetValue(null);
        GroundRayMask = (int)ground.GetValue(null);
        PhysicsMasksKnown = BlockedRayMask != 0 && GroundRayMask != 0;
    }

    public float QueuedDodge(Player p) => QueuedDodgeTimer is null ? float.NaN : QueuedDodgeTimer(p);
}
