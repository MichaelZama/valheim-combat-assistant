# After a Valheim update

The plugin only runs on game builds whose `assembly_valheim.dll` it has been checked against. On any other build it loads, logs `accepted=False` and does nothing: no patches, no actions.

Checked build: Steam build 26249040, SHA-256 `9F959C0396EC4240D47FCBE5D0D062C428CC627244506DB5EA567F9D77B2B769` (see `GameBindings.VerifiedSha256`).

## Checking a new build

`tools/ApiDump` reads the game assembly's metadata and IL without loading or running it.

1. Build it:

   ```bash
   dotnet build tools/ApiDump -c Release
   ```

2. Print the members the plugin uses and compare them with the signatures in [`GameBindings.cs`](../src/CombatAssistant.Valheim/GameBindings.cs):

   ```bash
   dotnet tools/ApiDump/bin/Release/net10.0/ApiDump.dll "<Valheim>/valheim_Data/Managed/assembly_valheim.dll" Player::SetControls Player::Dodge Player::UpdateDodge Player::UseHotbarItem Player::ConsumeItem Player::CanConsumeItem Attack::Start Attack::OnAttackTrigger Projectile::Setup Character::RPC_Damage ZSyncAnimation::RPC_SetTrigger
   ```

3. Add `--il` to read a method body, or use `--callers Type::Member` to see who calls it. Check that the behaviour below still holds.
4. If everything matches, add the new SHA-256 (printed in `BepInEx/LogOutput.log`) to `[Compatibility] AcceptedAssemblySha256` in the config. Calibration profiles are per build, so the new build starts calibrating from zero.

## Vanilla behaviour the plugin relies on

- **Dodge.** `PlayerController.FixedUpdate` calls `Player.SetControls(...)`, which calls `Player.Dodge(dir)` for the dodge key. `Dodge` only queues the request for 0.5 s; `UpdateDodge` starts it if the player is on the ground, not attacking, not encumbered, not already dodging, not staggered and has the stamina. `Character.RPC_Damage` ignores a hit only if `hit.m_dodgeable && IsDodgeInvincible()`.
- **Potions.** Number keys call `Player.UseHotbarItem(i)` for i = 1..8, which uses the item at inventory position `(i-1, 0)`. `ConsumeItem` refuses a potion while an effect with the same name hash or the same category is active.
- **Movement direction.** `SetControls` turns `movedir` into world space with the flattened look direction; the plugin uses the same transform to know where you are moving.

## Hooks

All hooks are read-only: no prefix skips the original, none changes arguments or results.

| Target | Type | Purpose |
|---|---|---|
| `Player.SetControls` | Prefix + Postfix | manual input; the single point where an action is committed |
| `Player.Dodge` | Prefix | dodge request time, manual or automatic |
| `Player.UseHotbarItem` | Prefix | manual hotbar use pauses the assistant |
| `Player.ConsumeItem` | Postfix | confirms or rejects a potion request |
| `Attack.Start` | Postfix | an enemy attack starts |
| `Attack.OnAttackTrigger` | Prefix | the moment the game computes a melee hit (timing calibration) |
| `Projectile.Setup` | Postfix | projectile prediction |
| `ZSyncAnimation.RPC_SetTrigger` | Prefix | attacks of enemies simulated by another client |
| `Character.RPC_Damage` | Prefix + Postfix | hits on the local player (calibration only) |

After 5 plugin errors the plugin removes its own patches and stops.
