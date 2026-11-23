<div align="center">

# Combat Assistant

**Schiva al momento giusto, bevi prima che sia tardi.**

Una mod per Valheim che schiva al posto tuo i colpi dei nemici<br>
e beve la pozione giusta dall'inventario quando serve.

[![Build](https://github.com/MichaelZama/valheim-combat-assistant/actions/workflows/build.yml/badge.svg)](https://github.com/MichaelZama/valheim-combat-assistant/actions/workflows/build.yml)
![BepInEx 5](https://img.shields.io/badge/BepInEx-5-6A4C9C)
[![Licenza GPL-3.0](https://img.shields.io/badge/licenza-GPL--3.0-blue)](LICENSE)

**[⬇️ Scarica l'ultima versione](https://github.com/MichaelZama/valheim-combat-assistant/releases/latest)**

[English](README.md) · **Italiano**

</div>

---

## Come funziona

Combat Assistant tiene d'occhio i nemici intorno a te. Quando un colpo sta per arrivare, schiva al momento giusto in una direzione libera. Quando vita o stamina scendono troppo, beve una pozione da qualsiasi punto dell'inventario, partendo dalle più piccole. Dopo un colpo pesante di fuoco, gelo o veleno, beve la pozione di resistenza corrispondente.

Preme solo gli stessi "tasti" che premeresti tu: il gioco applica tutte le sue regole, quindi senza stamina non si schiva. Non modifica vita, danni né altro.

Agisce appena installata. Le pozioni funzionano subito; la schivata parte quando ha imparato i tempi (vedi [Primi passi](#primi-passi)).

## Funzioni

| | |
|---|---|
| 🛡️ **Schivata** | Schiva i colpi delle creature che ha imparato a prevedere, corpo a corpo e proiettili. I colpi che potrebbero ucciderti, o toglierti il 20% della vita, vengono sempre schivati. |
| 🧪 **Pozioni** | Pozioni di vita, stamina e resistenza da qualsiasi punto dell'inventario, partendo dalle più piccole. Vedi [Pozioni](#pozioni). |
| 📏 **Impara da te** | Misura i tempi della tua schivata e di ogni attacco nemico mentre giochi. Inizia a schivare quando ha abbastanza dati. |
| ✋ **Comandi tu** | Si fa da parte quando agisci tu, e si ferma in menu, chat, inventario e mappa. |
| 🌍 **Multigiocatore** | Funziona sui server e con gli amici; agisce solo per il tuo personaggio. |
| 🇮🇹 **Lingue** | Pannello in italiano se il gioco è in italiano, altrimenti in inglese. |

## Installazione

1. Installa [BepInExPack Valheim](https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/), se non lo hai già.
2. Scarica `CombatAssistant.dll` dall'**[ultima release](https://github.com/MichaelZama/valheim-combat-assistant/releases/latest)**.
3. A gioco chiuso, mettilo in `Valheim\BepInEx\plugins\CombatAssistant\`.
4. Avvia il gioco. A destra compare un piccolo pannello.

Serve solo sul tuo PC: il server e gli altri giocatori non ne hanno bisogno.

> [!IMPORTANT]
> Questa mod combatte in parte al posto tuo. Usala solo dove è ben accetta: in single player o su server dove tutti sono d'accordo.

## Tasti

| Tasto | A cosa serve |
|---|---|
| `F8` | Accende o spegne l'assistente. |
| `Alt sinistro` (tenuto) | Mette in pausa ogni azione automatica. |
| `F9` | Apre il menu del pannello (le azioni si fermano). Poi: `F10` schivata sì/no, `F11` pozioni sì/no. `F9` o `Esc` per chiudere. |

## Primi passi

1. Gioca normalmente. Schiva a mano ogni tanto e lasciati attaccare: il pannello mostra l'avanzamento della calibrazione (`Schiva a mano per calibrare: 4/10`).
2. Quando il pannello dice `Pronto`, la schivata automatica è attiva. Puoi spegnerla quando vuoi con `F9` e poi `F10`.

Ogni attacco nemico viene imparato a parte, quindi le creature nuove richiedono qualche incontro prima di essere schivate. Dettagli (in inglese) in [How it works](docs/how-it-works.md).

## Pozioni

Le pozioni vengono prese da **qualsiasi punto dell'inventario**, non solo dalla hotbar. Tienile dove preferisci.

| Quando | Cosa beve |
|---|---|
| Vita al **30%** o meno, e hai perso vita per un colpo negli ultimi 10 secondi | Idromele curativo: minore, medio o maggiore |
| Un colpo di una creatura la cui parte di **fuoco, gelo o veleno** toglie da sola il **20% della vita massima** | La resistenza giusta: vino d'orzo resistente al fuoco, idromele resistente al gelo o idromele resistente al veleno |
| Stamina al **25%** o meno, in combattimento o entro 3 secondi dalla fine, e hai perso vita per un colpo negli ultimi 10 secondi | Idromele della stamina: minore o medio |

Se servono più cose insieme, segue quest'ordine: vita, poi resistenza, poi stamina. La schivata viene sempre prima.

**Quale sceglie:** prima la pozione **più piccola**, così le grandi restano per quando servono davvero. A parità, prende prima quella nella hotbar.

**Non beve quando:**

- la pozione è ancora in ricarica, o lo stesso effetto è già attivo;
- un effetto di vita o stamina sta già recuperando abbastanza;
- non ti ha colpito niente negli ultimi 10 secondi. Le pozioni di vita e stamina servono quando sei in pericolo, non quando la barra è bassa: appena mangi, vita e stamina massime salgono di colpo e la barra sembra bassa mentre si riempie da sola;
- sta per partire una schivata;
- sei in un menu, in chat, nell'inventario o sulla mappa, oppure stai usando tu un oggetto.

Contano anche le resistenze già attive: con la resistenza al gelo addosso, un colpo di gelo vale la metà, quindi può non servire un'altra pozione.

## Impostazioni

Dopo il primo avvio puoi modificare `BepInEx\config\combatassistant.valheim.client.cfg`. Le più utili:

| Impostazione | Predefinito | A cosa serve |
|---|---|---|
| `HealthThreshold` | `0.30` | Beve una pozione di vita al 30% di vita o meno. |
| `StaminaThreshold` | `0.25` | Beve una pozione di stamina al 25% di stamina o meno. |
| `RecentHitSeconds` | `10` | Pozioni di vita e stamina solo se hai perso vita per un colpo entro questi secondi. |
| `[Potions] Whitelist` | idromele di vita e stamina | Pozioni di vita e stamina che può usare (nomi degli oggetti). |
| `[Resistance] Whitelist` | `BarleyWine`, `MeadFrostResist`, `MeadPoisonResist` | Pozioni di resistenza che può usare (nomi degli oggetti). |
| `MinConfidence` | `0.85` | Schiva solo gli attacchi che ti colpiscono almeno l'85% delle volte. |
| `LethalOverride` | `true` | Schiva sempre i colpi che potrebbero ucciderti. |
| `[Resistance] Enabled` | `true` | Beve le pozioni di resistenza dopo i colpi elementali pesanti. |
| `[Resistance] HeavyHitFraction` | `0.20` | Quanto deve essere grande la parte di fuoco, gelo o veleno di un colpo, rispetto alla vita massima. |

## Disinstallare

Chiudi il gioco ed elimina `BepInEx\plugins\CombatAssistant\`. Se vuoi, elimina anche `BepInEx\config\combatassistant.valheim.client.cfg` e `BepInEx\config\CombatAssistant\` (dati di calibrazione). La mod non scrive mai nel mondo né nel personaggio.

## Dopo un aggiornamento di Valheim

La mod agisce solo sulla versione del gioco su cui è stata verificata. Dopo un aggiornamento resta caricata ma non fa niente, finché non esce una nuova versione della mod.

## Compilare da sorgente

C# per BepInEx 5 (`netstandard2.1`). Servono l'SDK .NET 10 e Valheim con BepInEx installato.

1. Copia `local.props.example` in `local.props` e inserisci i percorsi del gioco.
2. Compila, testa e crea il pacchetto:

```bash
dotnet test CombatAssistant.sln -c Release
```

```powershell
powershell -ExecutionPolicy Bypass -File tools/Package.ps1
```

Il plugin finisce in `artifacts/BepInEx/plugins/CombatAssistant/CombatAssistant.dll`.

GitHub Actions compila e testa il core indipendente dal gioco a ogni push su `main`; le DLL del gioco non si possono ridistribuire, quindi il plugin si compila in locale. Note per sviluppatori (in inglese): [How it works](docs/how-it-works.md) e [After a Valheim update](docs/game-updates.md).

## Licenza

[GPL-3.0](LICENSE)
