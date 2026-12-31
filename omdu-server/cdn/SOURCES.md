# CDN content: origin of every file

Everything here is compiled into OmduServer and served under `BaseCDNContentURL` (`http://<host>:<http port>/cdn/`).
A `cdn` folder next to the installed server overrides/extends it with the same relative paths.

| Path | Origin |
|------|--------|
| `News/patch-2-7.html` | Written for this server: a summary (not a copy) of the published Patch 2.7 "A Betta Meta" notes (Orcs Must Die! Unchained wiki, https://orcsmustdieunchained.gamepedia.com/Patch_2.7) and the 2.7.1 changelog of 2018-04-25 (https://games.softpedia.com/progChangelog/Orcs-Must-Die-Unchained-Changelog-146415.html). Opened by the home page's large tile. |
| `Mod/progress.png` | Drawn for this project (abstract bar chart); the picture of mod mode's "Progress+" page (docs/progress-mod.md). |

## Not recoverable (nothing served, client falls back)

The live `BaseCDNContentURL` was sent by the server at login and never appeared in the client, its config files or any
public page, so the CDN host is unknown. The Wayback Machine and the fandom wiki image host could not be reached
from the build environment either. So none of these exist here:

* Home page / store tile art (`ContentDefinition.PrimaryAsset`, `URLImages`), store offer art (`StoreDataOffer.ImageName`),
  community event splash images (`SplashImageCDNPath`). Missing image -> 404 -> `UIWebTexture` keeps what the prefab shows.
* Hero power and skin preview videos (`Videos/<lang>/<name>.mp4` + `.srt`), the Sabotage how-to video
  (`Videos/<lang>/sabotage.mp4`), content-box videos (`Videos/<name>.ogv`). Missing video -> the client shows its own
  "video currently unavailable" message (`VideoPlayer_CurrentlyUnavailable`).

If any of these turn up, put them in the server's `cdn` folder under the path above and note the origin here.
