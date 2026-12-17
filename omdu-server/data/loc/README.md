# data/loc: the menu's localization tables

The OMDU menu (Unity 5.3 "SpitfireDashboard") does not keep its text in `resources.assets` or `sharedassets0.assets`.
`RGameMgr.Awake` reads it from a plain file next to the data folder:

    Dashboard/Bin/SpitfireDashboard_Data/StreamingAssets/Localization/<lang>/Dashboard_<lang>.txt

(NGUI `Localization` + `ByteReader.ReadDictionary`: UTF-8, one `key = value` per line, `//` comments, `\n` escapes,
keys case-insensitive; a missing key is shown as the key itself).

How this folder is filled:

    python3 -I tools/loc/extract_loc.py <game root or SpitfireDashboard_Data> [data/loc]

It copies every `Localization/<lang>/Dashboard_<lang>.txt` here as `Dashboard_<lang>.txt`, scans the two `.assets`
files with UnityPy (`pip install UnityPy`) for any TextAsset shaped like such a table, and prints the quest /
achievement GUIDs that have text plus every "%" bonus line.

Status (2026-12-15): the player's `en` and `tr` tables exist (uploaded copy of the install); run the script on them to
fill this folder locally. `tr` holds keys only (every value empty): no Turkish translation exists. The quest and
achievement GUIDs the server sends are fixed in code to the live ones (QuestSystem.cs, AchievementSystem.cs), so the
server no longer needs this table at run time; LocTable only uses it to log unresolved keys at startup. A copy of the
English table is test data in omdu-tests/TestData.

These files are the game's own text: they are for local use (the server reads `Dashboard_en.txt` from here, or from
the player's install via GameRoot in match-config.json, see LocTable.cs) and are not shipped with the server.
