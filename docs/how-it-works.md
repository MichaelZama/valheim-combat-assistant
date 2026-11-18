# How it works

Combat Assistant only ever does two things a player can do with the keyboard:

- **dodge** through the same entry point vanilla uses for the dodge key (`Player.Dodge`);
- **drink a potion** from hotbar slots 1–8 through the same entry point as the number keys (`Player.UseHotbarItem`).

It never changes health, stamina, timers, effects or damage. The game applies all its normal rules: no stamina, no dodge.

## One cycle

Every time the game reads your input (`Player.SetControls`), the plugin:

1. takes a **snapshot** of everything it needs: health, stamina, hotbar, active effects, incoming hits, safe dodge directions;
2. asks the **planners** for a decision: a dodge always wins over a potion, and a coming dodge keeps the potion waiting;
3. right before acting, takes a **second snapshot** and acts only if nothing changed (same item in the slot, no manual input, same effects…);
4. waits for the game to **confirm** the action before planning another one.

Anything unknown counts as unsafe: missing data turns off only the feature that needs it.

## Calibration

Dodges are only automatic once the plugin has measured, on your PC, how the game times things. It learns by watching you play, in test mode too:

| What | How it is measured | Used for |
|---|---|---|
| Your dodge | Delay from the dodge request to invincibility, and how long invincibility lasts. Manual dodges count. | When to request the dodge |
| Each enemy attack (`<creature>|<animation>`) | Time from the start of the attack to the moment the game computes the hit; how often it hits when aimed at you. | The hit window and whether it is worth dodging |
| Projectiles | Predicted contact (ballistic, sphere around the player) compared with the real hit. | The hit window of projectiles |

Settings that matter (in `combatassistant.valheim.client.cfg`):

- `MinCalibrationSamples` (default 10): samples needed for your dodge and for each attack.
- `MinPrecisionAttempts` (default 5): attempts aimed at you before an attack's hit rate is trusted.
- `MinConfidence` (default 0.85): attacks that hit less often than this are not dodged.
- `LethalOverride` and `HeavyHitFraction` (default 20%): a hit that could kill you, or take at least 20% of your max health, is dodged even below `MinConfidence`.

Misses do not count against an attack if you had already moved out of its reach. Calibration data is saved per game build in `BepInEx/config/CombatAssistant/profiles/`. To start over, close the game and delete that file.

## Multiplayer

Enemies simulated by another player's PC do not start their attacks on yours. The plugin recognises them from the replicated animation trigger and adds a network delay it measures over 10 hits. The attack must have been calibrated locally at least once. Their projectiles are not seen.

## Limits

- Melee reach uses the attack's range, width and arc at the moment it starts; it does not follow the swing.
- Projectiles are predicted once, when they spawn: no homing, explosions or bounces.
- A dodge direction is used only if the whole path is free (walls, drops over 1.2 m, water).
- Thresholds are statistics, not guarantees. The plugin cannot promise you will not get hit.
