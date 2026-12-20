# Backstage Pass Song Browser

A BepInEx mod that adds an in-game chart browser. Press **F7** in the menus to search the
[Chorus Encore](https://www.enchor.us) chart database (the community index of Clone Hero charts) and download charts
straight into your songs folder. The [Backstage Pass song loader](https://github.com/Codewow/backstage-pass) then
picks them up.

Charts are made and uploaded by the community. This mod only searches and downloads them; it doesn't host anything.

## Screenshots

![Searching Chorus Encore from the game](docs/screenshots/song-browser.png)
*Search results with instrument and difficulty filters, and the download queue.*

## Features

- Search by text, with filters for instrument, difficulty, drum type and reviewed drums, and a sort order.
- Results show length, charter and which parts are charted. Charts you already have are marked, and "Hide owned"
  hides them.
- A download queue with progress, Cancel and Retry. `.sng` packages are unpacked into a normal song folder
  (song.ini is written last, so a half-finished download never looks like a song).
- Charts go into a new folder: `<SongsFolder>\Downloads\<Artist - Title (Charter)>`. Nothing in your songs folder is
  replaced.
- **Rescan** asks the song loader to pick up new downloads.

## Being polite to Chorus Encore

The browser is built to go easy on a free community service:

- one search at a time, at least one second apart, with results cached for ten minutes;
- `429` / `503` answers are honoured (`Retry-After`, `X-Search-Backoff-Ms`), and repeated failures stop with a message
  instead of retrying forever;
- one download at a time by default (at most two);
- a plain `BackstagePassSongBrowser/<version>` User-Agent. Nothing about you or your game is sent.

## Install

Requires the Backstage Pass song loader (0.4.0 or later). Install both with the
[Backstage Pass Mod Manager](https://github.com/Codewow/backstage-pass-mod-manager): Mods page (F10) > Install mod...,
then pick the release zip.

## Controls

| Key | |
| --- | --- |
| F7 | Open / close the browser (menus only) |
| Enter | Search |
| PgUp / PgDn | Previous / next page of results |
| Esc | Close |

The game's menus ignore keyboard, controller and mouse input while the browser is open.

## Settings

`BepInEx/config/local.backstagepass.songbrowser.cfg`:

| Section | Key | Default | |
| --- | --- | --- | --- |
| General | ToggleKey | F7 | Key that opens and closes the browser. |
| General | SongsFolder | (empty) | Download into this folder instead of the song loader's songs folder. |
| General | UiScale | 1.0 | Extra UI scale. |
| General | BlockGameInput | true | Stop the game's menus reacting to keys and controllers while open. |
| General | BlockGameMouse | true | Stop the game's UI reacting to the mouse while open. |
| Downloads | DownloadFolderName | Downloads | Subfolder of the songs folder that downloads go into. |
| Downloads | MaxConcurrentDownloads | 1 | 1 or 2. |

## Batch download from a list (command line)

`tools/BatchDownload` downloads a whole list of songs with the same client, rate limits, checks and unpacking as the
in-game browser, without the game running. The list has one `Artist - Title` per line.

```
dotnet run -c Release --project tools/BatchDownload -- songs.txt --out "<folder>\Downloads" --library "<your songs folder>"
```

- Songs already in a `--library` folder (or in `--out`) are skipped.
- A song is downloaded only when a chart's artist and title both match. Covers and near-misses are left out and listed
  as `nomatch` with the closest results.
- When several charts match, it picks the one with the most parts, then the newest.
- One search at a time, one download at a time, with a pause between songs.
- Every result goes to `batch-state.tsv` next to the `--out` folder. Stop with Ctrl+C or by creating a `STOP` file
  there, and run the same command again to carry on where it left off.
- It stops if the drive has less than 25 GB free (`--min-free-gb`).

To play the songs, add the `--out` folder to the loader's `ExtraSongFolders` setting (or download into your songs
folder).

## Build

Copy `local.props.example` to `local.props`, set `GameDir` to the game folder (with BepInEx installed and the game
launched once), then `dotnet build src -c Release`. `test/` has offline tests for `.sng` unpacking, the library index, the API request and response shapes
and the download queue (no network unless you pass a real `.sng` file).

## License

MIT. See [LICENSE](LICENSE).
