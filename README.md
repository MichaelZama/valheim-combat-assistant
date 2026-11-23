<div align="center">

# Combat Assistant

**Dodge on time, drink before it is too late.**

A Valheim mod that dodges incoming enemy hits for you<br>
and drinks the right potion from your inventory when you need it.

[![Build](https://github.com/MichaelZama/valheim-combat-assistant/actions/workflows/build.yml/badge.svg)](https://github.com/MichaelZama/valheim-combat-assistant/actions/workflows/build.yml)
![BepInEx 5](https://img.shields.io/badge/BepInEx-5-6A4C9C)
[![License GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)

**[⬇️ Download the latest version](https://github.com/MichaelZama/valheim-combat-assistant/releases/latest)**

**English** · [Italiano](README.it.md)

</div>

---

## How it works

Combat Assistant watches the enemies around you. When a hit is about to land, it dodges at the right moment, in a direction that is free. When your health or stamina gets low, it drinks a potion from anywhere in your inventory, smallest first. After a heavy fire, frost or poison hit, it drinks the matching resistance potion.

It only presses the same "keys" you would: the game applies all its normal rules, so without stamina there is no dodge. It does not change health, damage or anything else.

It acts as soon as it is installed. Potions work right away; dodging starts once it has learned the timings (see [First steps](#first-steps)).

## Features

| | |
|---|---|
| 🛡️ **Dodge** | Dodges creature hits it has learned to predict, melee and projectiles. Hits that could kill you, or take 20% of your health, are always dodged. |
| 🧪 **Potions** | Health, stamina and resistance potions from anywhere in your inventory, smallest first. See [Potions](#potions). |
| 📏 **Learns from you** | It measures the timing of your dodge and of each enemy attack while you play. Dodging starts once it has enough data. |
| ✋ **You stay in control** | It steps aside when you act yourself, and pauses in menus, chat, inventory and map. |
| 🌍 **Multiplayer** | Works on servers and with friends; it only acts for your own character. |
| 🇮🇹 **Languages** | Panel in Italian when the game is in Italian, otherwise in English. |

## Installation

1. Install [BepInExPack Valheim](https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/), if you do not have it yet.
2. Download `CombatAssistant.dll` from the **[latest release](https://github.com/MichaelZama/valheim-combat-assistant/releases/latest)**.
3. With the game closed, put it in `Valheim\BepInEx\plugins\CombatAssistant\`.
4. Start the game. A small panel appears on the right.

Only your PC needs it: the server and other players do not.

> [!IMPORTANT]
> This mod plays part of the combat for you. Use it only where that is welcome: in single player, or on servers where everyone agrees.

## Keys

| Key | What it does |
|---|---|
| `F8` | Turn the assistant on or off. |
| `Left Alt` (hold) | Pause every automatic action. |
| `F9` | Open the panel menu (actions pause). Then: `F10` dodge on/off, `F11` potions on/off. `F9` or `Esc` to close. |

## First steps

1. Play normally. Dodge by hand now and then, and let enemies attack you: the panel shows the calibration progress (`Dodge manually to calibrate: 4/10`).
2. When the panel says `Ready`, automatic dodging is on. Turn it off any time with `F9`, then `F10`.

Each enemy attack is learned separately, so new creatures need a few encounters before they are dodged. Details in [How it works](docs/how-it-works.md).

## Potions

Potions are taken from **anywhere in your inventory**, not only the hotbar. Keep them wherever you like.

| When | What it drinks |
|---|---|
| Health at or below **30%**, and you lost health to a hit in the last 10 seconds | Health mead: minor, medium or major |
| A creature hit whose **fire, frost or poison** part alone takes **20% of your max health** | The matching resistance: fire resistance barley wine, frost resistance mead or poison resistance mead |
| Stamina at or below **25%**, in combat or within 3 seconds after it, and you lost health to a hit in the last 10 seconds | Stamina mead: minor or medium |

If more than one applies, it goes in that order: health, then resistance, then stamina. A dodge always comes first.

**Which one:** the **smallest** potion first, so the big ones stay for when you really need them. With equal potions it takes the one in the hotbar first.

**It does not drink when:**

- the potion is still on cooldown, or the same effect is already active;
- a health or stamina effect is already restoring enough;
- nothing has hit you in the last 10 seconds. Health and stamina potions are for danger, not for a low bar: right after eating, max health and stamina jump up and the bar looks low while it refills on its own;
- a dodge is about to start;
- you are in a menu, the chat, the inventory or the map, or you are using an item yourself.

Resistances already active count too: with a frost resistance on, a frost hit only counts for half, so it may not need another potion.

## Settings

After the first launch you can edit `BepInEx\config\combatassistant.valheim.client.cfg`. The most useful ones:

| Setting | Default | What it does |
|---|---|---|
| `HealthThreshold` | `0.30` | Drink a health potion at or below 30% health. |
| `StaminaThreshold` | `0.25` | Drink a stamina potion at or below 25% stamina. |
| `RecentHitSeconds` | `10` | Health and stamina potions only if you lost health to a hit within this many seconds. |
| `[Potions] Whitelist` | health and stamina meads | Health and stamina potions it may use (item names). |
| `[Resistance] Whitelist` | `BarleyWine`, `MeadFrostResist`, `MeadPoisonResist` | Resistance potions it may use (item names). |
| `MinConfidence` | `0.85` | Dodge only attacks that hit you at least 85% of the time. |
| `LethalOverride` | `true` | Always dodge hits that could kill you. |
| `[Resistance] Enabled` | `true` | Drink resistance potions after heavy elemental hits. |
| `[Resistance] HeavyHitFraction` | `0.20` | How big the fire, frost or poison part of a hit must be, as a share of max health. |

## Uninstall

Close the game and delete `BepInEx\plugins\CombatAssistant\`. Optionally also delete `BepInEx\config\combatassistant.valheim.client.cfg` and `BepInEx\config\CombatAssistant\` (calibration data). The mod never writes to your world or character.

## After a Valheim update

The mod only acts on the game version it was checked against. After an update it stays loaded but does nothing until a new version of the mod is released.

## Building from source

C# for BepInEx 5 (`netstandard2.1`). You need the .NET 10 SDK and Valheim with BepInEx installed.

1. Copy `local.props.example` to `local.props` and set the paths of your game.
2. Build, test and package:

```bash
dotnet test CombatAssistant.sln -c Release
```

```powershell
powershell -ExecutionPolicy Bypass -File tools/Package.ps1
```

The plugin ends up in `artifacts/BepInEx/plugins/CombatAssistant/CombatAssistant.dll`.

GitHub Actions builds and tests the game-independent core on every push to `main`; the game DLLs cannot be redistributed, so the plugin itself is built locally. Developer notes: [How it works](docs/how-it-works.md) and [After a Valheim update](docs/game-updates.md).

## License

[GPL-3.0](LICENSE)
