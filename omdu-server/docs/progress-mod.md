# Mod mode: better account progression

An optional second way to play. Everything here is this project's own design, not behaviour of the live game. The
original mode is the default and does not change.

| Shortcut | Mode | Accounts |
|----------|------|----------|
| OMDU | original | `accounts\` |
| OMDU Mod | mod | `accounts-mod\` |

The first time a player logs in to mod mode, their original account is copied to `accounts-mod\`. From then on the two
accounts are separate: mod mode never writes to `accounts\`, and progress made in one mode does not appear in the other.
Both folders are part of the automatic backups in `account-backups\`.

The server applies all of it. In online co-op the host's shortcut decides the mode for everybody, each player earns on
their own account, and those accounts are on the host's PC.

## What it adds

Percentages are taken from what the original rules pay for the game itself. They add up; they do not multiply.

| Feature | Default |
|---------|---------|
| Every finished game | +50% XP, +100% Skulls |
| Two or more people in the game | +20% XP and Skulls |
| Win streak | +5% XP and Skulls per win in a row after the first, at most +25%; a defeat resets it |
| First win of the day (UTC) | +100% XP, 150 Skulls x difficulty (1 to 4), one chest of that difficulty |
| Season (calendar month, UTC) | rewards at 5, 15 and 30 wins |
| Difficulty mastery | one-time rewards for half and for all stars on a difficulty's Survival battlegrounds |
| Prestige | after the level cap every 2400 XP pays a Rift Lord chest and 500 Skulls |
| Chests | a card of 3 stars or better at least every 3rd card chest, 4 stars every 10th; cards your traps still need are likelier, most of all for traps in a deck |

Endless runs past wave 5 count for the first win of the day; Endless neither feeds nor breaks a streak. Cancelled games,
games a player left early and the prologue pay nothing extra.

A guarantee uses the best rarity the chest can hold: if its pool has no 4-star card, it gives the next lower rarity.

## Where players see it

The unmodified menu shows it as the community event "Progress+" (profile, events tab, and the event box on the home page):
one bar each for the first win, the streak, the season, mastery and prestige. The reward page after a game names every XP
bonus. Rewards arrive in the inbox.

`GET /omdu/mode` returns `mod` or `original`. `GET /omdu/progress` returns the same progress as JSON for the players who
are online (names, no Steam IDs).

## Settings

`progress-mod.json` next to the server. The shortcuts only change `Enabled`; every other field keeps your value, and a
missing field uses the default. If the file cannot be read, the server starts in original mode.

```json
{
  "Enabled": true,
  "XpPercent": 50,
  "SkullPercent": 100,
  "PartyPercent": 20,
  "StreakStepPercent": 5,
  "StreakMaxPercent": 25,
  "FirstWinXpPercent": 100,
  "FirstWinSkullsPerDifficulty": 150,
  "RareChestEvery": 3,
  "EpicChestEvery": 10,
  "NeededCardWeight": 2,
  "DeckCardWeight": 4,
  "PrestigeXp": 2400
}
```

## Tests

`MOD=1 omdu-tests/run-tests.sh` runs the whole menu simulation in mod mode. Without `MOD=1` the same stage checks that
nothing of the mod shows in original mode.
