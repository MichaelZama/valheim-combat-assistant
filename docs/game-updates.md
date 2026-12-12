# After a Valheim update

The plugin only runs on game builds whose `assembly_valheim.dll` it has been checked against. On any other build it loads, logs `accepted=False` and does nothing: no patches, no actions.

Checked build: Steam build 27032906, SHA-256 `9D03AE0E9A4C3C891EAB1A2981B8892D43A8C5654F272864276EBBB12D8CC25C` (see `GameBindings.VerifiedSha256`).

## Checking a new build

`tools/ApiDump` reads the game assembly's metadata and IL without loading or running it.

1. Build it:

   ```bash
   dotnet build tools/ApiDump -c Release
   ```

2. Print the members the plugin uses and compare them with the signatures in [`GameBindings.cs`](../src/CombatAssistant.Valheim/GameBindings.cs):

   ```bash
   dotnet tools/ApiDump/bin/Release/net10.0/ApiDump.dll "<Valheim>/valheim_Data/Managed/assembly_valheim.dll" Player::SetControls Player::Dodge Player::UpdateDodge Humanoid::UseItem Player::ConsumeItem Player::CanConsumeItem Attack::Start Attack::OnAttackTrigger Projectile::Setup Character::RPC_Damage ZSyncAnimation::RPC_SetTrigger
   ```

3. Add `--il` to read a method body, or use `--callers Type::Member` to see who calls it. Check that the behaviour below still holds.
4. If everything matches, add the new SHA-256 (printed in `BepInEx/LogOutput.log`) to `[Compatibility] AcceptedAssemblySha256` in the config. Calibration profiles are per build, so the new build starts calibrating from zero.

## Vanilla behaviour the plugin relies on

- **Dodge.** `PlayerController.FixedUpdate` calls `Player.SetControls(...)`, which calls `Player.Dodge(dir)` for the dodge key. `Dodge` only queues the request for 0.5 s; `UpdateDodge` starts it if the player is on the ground, not attacking, not encumbered, not already dodging, not staggered and has the stamina. `Character.RPC_Damage` ignores a hit only if `hit.m_dodgeable && IsDodgeInvincible()`.
- **Potions.** Number keys call `Player.UseHotbarItem(i)`, right-clicking an item calls `InventoryGui.OnRightClickItem`; both end in `Humanoid.UseItem(inventory, item, fromInventoryGui)`. With `fromInventoryGui = true` it skips offering the item to the hovered object and, for consumables, calls `ConsumeItem`. `ConsumeItem` refuses a potion while an effect with the same name hash or the same category is active.
- **Elemental damage.** `HitData.m_damage` carries `m_fire`, `m_frost` and `m_poison`. `HitData.ApplyModifier` scales them by the player's modifier: slightly resistant 0.75, resistant 0.5, very resistant 0.25, slightly weak 1.25, weak 1.5, very weak 2, immune or ignore 0.
- **Movement direction.** `SetControls` turns `movedir` into world space with the flattened look direction; the plugin uses the same transform to know where you are moving.

## Hooks

All hooks are read-only: no prefix skips the original, none changes arguments or results.

| Target | Type | Purpose |
|---|---|---|
| `Player.SetControls` | Prefix + Postfix | manual input; the single point where an action is committed |
| `Player.Dodge` | Prefix | dodge request time, manual or automatic |
| `Humanoid.UseItem` | Prefix | manual item use (hotbar key or right-click) pauses the assistant |
| `Player.ConsumeItem` | Postfix | confirms or rejects a potion request |
| `Attack.Start` | Postfix | an enemy attack starts |
| `Attack.OnAttackTrigger` | Prefix | the moment the game computes a melee hit (timing calibration) |
| `Projectile.Setup` | Postfix | projectile prediction |
| `ZSyncAnimation.RPC_SetTrigger` | Prefix | attacks of enemies simulated by another client |
| `Character.RPC_Damage` | Prefix + Postfix | hits on the local player: calibration and heavy elemental hits |

After 5 plugin errors the plugin removes its own patches and stops.
