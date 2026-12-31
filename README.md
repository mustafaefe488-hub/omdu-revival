# OMDU Revival

**A server emulator and toolchain that make *Orcs Must Die! Unchained* playable again, with the original client, the original menu and the final live patch's progression.**

![status](https://img.shields.io/badge/status-active%20development-orange)
![license](https://img.shields.io/badge/license-MIT-blue)
![.NET](https://img.shields.io/badge/.NET-8-512BD4)
![platform](https://img.shields.io/badge/platform-Windows-0078D6)

Robot Entertainment shut down the official *Orcs Must Die! Unchained* servers in April 2019. The client is still free on
Steam (app 427270), but it cannot get past the login screen without its backend. OMDU Revival reimplements that backend
from scratch so the unmodified game, with its own menu, accounts, progression and match flow, runs again on a player's
own PC or for a group of friends.

> **No game content is included.** This repository contains only original code and configuration. You need your own
> Steam installation of the game. OMDU Revival is a non-commercial fan project. It is not affiliated with or endorsed by
> Robot Entertainment.

---

## Project status

**Actively in development.** The core loop works end to end on real hardware, and work continues on accuracy and the
modes that have not yet been verified in-game.

| Area | State |
|---|---|
| Login, encrypted session, account creation, prologue | Working, verified in-game |
| Main menu, heroes, trap and card decks, store, quests, achievements, daily login | Working (automated tests) |
| Survival matches: map order, wave count, par time, solo/party damage scaling, star rating | Working, verified in-game |
| Post-game screen: rewards, XP, rift points, chests | Working, verified in-game |
| Endless, Chaos Trials (keystone modifiers), weekly challenges | Implemented, in-game verification in progress |
| Online co-op with friends (LAN / VPN) | Implemented, in-game verification in progress |
| Sabotage (two linked game worlds) | Implemented, in-game verification in progress |
| Mod mode: optional extra progression (streaks, season, mastery, prestige) on a separate copy of the account | Implemented, in-game verification in progress |

## Architecture

```
 SpitfireDashboard.exe  ──TCP 2302 (RSA + AES)──►  omdu-server  ◄──HTTP 8081──  omdu-hook (inside SpitfireGame.exe)
   (original Unity menu)  ──HTTP 8080 (router, CDN)─►  (.NET 8)                    (host runs as a UE3 listen server)
                                                                                    ◄──UDP 7777──  friends' game clients
```

| Component | Language | Description |
|---|---|---|
| [`omdu-server/`](omdu-server) | C# / .NET 8 | Server emulator. Implements the menu's binary protocol (length-prefixed packets, RSA key exchange, AES), accounts and persistence with atomic writes and backups, progression, inventory, decks, store, quests, achievements, parties, lobbies, matchmaking and post-game rewards. |
| [`omdu-hook/`](omdu-hook) | C++ (MinHook) | Proxy `X3DAudio1_7.dll` loaded by the Unreal Engine 3 game. Turns the lobby owner's game into a listen server, applies each player's loadout, restores server-driven behaviour that the shipped binary only enables on dedicated servers (wave limits, par time, keystone modes), and reports match results. Functions are located by signature. |
| [`omdu-installer/`](omdu-installer) | C# / WinForms | Windows installer: locates the Steam install, backs up and patches the client, installs the server, configures firewall rules, and supports repair and clean uninstall. |
| [`omdu-tests/`](omdu-tests) | C# | End-to-end test harness that drives the server with the game's own client networking code: login through match results, about 700 packets per run. |
| [`graphics/`](graphics) | INI / Python | ReShade presets and HD texture tools (export, upscale, re-inject UE3 package textures, with backups). |
| [`tools/game-code/`](tools/game-code) | Bash | Regenerates the game-derived protocol sources from the user's own installation (see below). |

## Building from source

**Requirements:** .NET 8 SDK, Git, Bash (Git Bash on Windows), and the MinGW-w64 cross compiler (`x86_64-w64-mingw32-g++`) for the hook.

1. **Generate the protocol sources from your own copy of the game.** The server uses the client's network message
   classes. They are the game's code, so they are not distributed here. The script decompiles them from your local
   `Assembly-CSharp.dll` with ILSpy and applies a small patch:
   ```bash
   tools/game-code/extract.sh "/c/Program Files (x86)/Steam/steamapps/common/OrcsMustDieUnchained"
   ```
2. **Server:** `cd omdu-server && dotnet build -c Release`
3. **Hook:** `cd omdu-hook && ./build.sh` (output: `build/X3DAudio1_7.dll`)
4. **Tests:** `OMDU_CLIENT_DATA="<game>/Dashboard/Bin/SpitfireDashboard_Data" ./omdu-tests/run-tests.sh`
5. **Installer package:** `./omdu-installer/build.sh` (output: `release/OMDU-Kurulum.zip`)

## Installing and playing

Run the installer, start the game from Steam, and log in as usual. Step-by-step instructions, including playing with
friends over a VPN, are in [`omdu-installer/docs/Kurulum.txt`](omdu-installer/docs/Kurulum.txt). This guide is
currently in Turkish; an English version is on the roadmap.

## Design principles

- **Faithful to the final live patch.** Gameplay, balance and content are reproduced, not redesigned. Values are taken
  from the client's data and code wherever they exist. Remaining estimates are marked `GUESS` in the source and listed
  in [`omdu-server/docs/feature-coverage.md`](omdu-server/docs/feature-coverage.md).
- **Additions stay optional.** Anything the live game did not have lives in mod mode, which has its own shortcut and its
  own accounts; see [`omdu-server/docs/progress-mod.md`](omdu-server/docs/progress-mod.md).
- **Unmodified game content.** Only a proxy DLL and configuration are added, and everything the installer changes can
  be restored.
- **Safe saves.** Account data uses atomic writes, rolling backups and corruption recovery.

## Roadmap

- In-game verification of Sabotage, Chaos Trials and online co-op
- Replace the remaining estimated values with data from live-era sources
- English installation guide
- Dedicated-server mode for always-on community hosting

## Documentation

- [`omdu-server/docs/game-re.md`](omdu-server/docs/game-re.md): reverse-engineering notes on the game binary and scripts
- [`omdu-server/docs/match-design.md`](omdu-server/docs/match-design.md): match hosting and result flow
- [`omdu-server/docs/feature-coverage.md`](omdu-server/docs/feature-coverage.md): feature coverage and known gaps
- [`omdu-server/docs/progress-mod.md`](omdu-server/docs/progress-mod.md): mod mode, its rewards and settings
- [`omdu-hook/README.md`](omdu-hook/README.md): hook internals and command-line switches

## Acknowledgements

- Built with the help of [Claude Code](https://claude.com/claude-code) (Anthropic), used for reverse engineering, implementation and testing.
- [MinHook](https://github.com/TsudaKageyu/minhook) by Tsuda Kageyu (BSD 2-Clause), bundled in `omdu-hook/third_party`.
- [ILSpy](https://github.com/icsharpcode/ILSpy), used to regenerate protocol sources locally.
- The *Orcs Must Die! Unchained* community, for keeping the game's memory alive.

## License

Code in this repository is released under the [MIT License](LICENSE). Third-party components keep their own licenses.
*Orcs Must Die! Unchained* and all related names, assets and content are the property of Robot Entertainment.
