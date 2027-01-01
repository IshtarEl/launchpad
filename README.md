<div align="center">

# Launchpad

**A glass launcher for Windows.** A 5×5 app grid, live widgets and a full-pad now-playing layer with time-synced lyrics — drawn as one translucent panel over the live desktop wallpaper.

One small `.exe`. Native C# / WinForms. No Electron, no runtime to install, no background services.

[Download `LaunchpadSetup.exe`](https://github.com/IshtarEl/launchpad/releases/latest) · [Install](#install) · [Build from source](#build-from-source)

</div>

![Launchpad grid over the live wallpaper](docs/screenshot-grid.png)

## What it is

Launchpad is a macOS-style launcher for Windows 10 and 11. It stays out of the way until you summon it — middle-click anywhere, right-click in the centre of the screen, or tap a touch screen — then opens as a rounded glass panel over whatever is already on your desktop.

It does **not** replace your wallpaper. The live wallpaper you already run (Lively Wallpaper, Wallpaper Engine, anything that paints the desktop) keeps playing underneath, visible through the frosted glass.

- **Native and small.** A single C# executable compiled with the C# 5 compiler that ships with Windows. No NuGet, no SDK, no installer framework.
- **Light on RAM.** ~5 MB and 0 % CPU while hidden; ~70 MB while open.
- **No accounts, no keys.** Track data comes from Windows itself (SMTC); lyrics come from LRCLIB (free and open). No Spotify token, no API key, nothing to sign into.
- **Out of the way.** Never overlaps the taskbar or a top bar; every app opens in front of it.

## Features

**Launcher**

- 5×5 tile grid with pages, category pills (`All`, `Pinned`, `Browsers`, `Dev & AI`, `Social`, `Media`, `Games`, `Tools`)
- Search pill — type and hit `Enter` to launch the top match
- Library Mode: the full Start Menu / AppX library, or just what you pinned
- Add apps from the `+ Add app` picker or by dragging files onto the pad; right-click a tile to open, remove, or reveal its location
- Real icons pulled from every shortcut, `.exe` and packaged app
- Click pulse on every control; cursor feedback; mouse wheel and `←` `→` page navigation

**Widgets** (left and right columns, toggleable)

- Date, clock, weather (wttr.in, no key), battery, a rotating quote card, Discover Apps
- **Now Playing** card with album cover and working transport buttons
- Everything in bold, monospaced-feel type, on dark glass cards

**Now Playing & lyrics layer**

- Opens from the **Lyrics** tab, the Now Playing card, or automatically (opt-in `Auto-open`)
- Large karaoke-swept current line (the sweep finishes when the line is sung, not when the next timestamp arrives), shrinking history above, dim upcoming lines below
- Spinning vinyl record carrying the album art; background gradient tinted from the cover
- Transport (prev / play-pause / next), a **Loop** toggle (Off → Loop all → Loop one → Off, pushed to the player over SMTC), lyric offset chips remembered per track, keyboard controls
- Any language — script-aware fonts for Latin, CJK, Indic, Thai, Lao, Khmer, Myanmar, Arabic/Hebrew, Cyrillic; right-to-left lines are laid out and swept from the right
- Script-agnostic lyric matching: accents and full-width forms folded, character-bigram fallback for scripts written without spaces, romanized database titles matched to original-script tracks
- Mutes the live wallpaper's own audio while the layer is open, restores it the moment it closes (crash-safe)
- Unsynced fallback is labelled clearly rather than sweeping against the wrong timing

**Glass and wallpaper**

- Live thumbnail of the desktop wallpaper mapped 1:1 behind the panel
- True anti-aliased rounded corners: per-pixel circle coverage, so the edges blend into the wallpaper
- Background modes: live wallpaper, bundled artwork, any image file, current static wallpaper, or a blurred desktop snapshot

## How it looks

<img src="docs/anatomy-grid.png" alt="The Launchpad grid, annotated" width="100%">

1. **Top bar** — search pill (`Esc` clears it), **Library Mode** (full Start Menu library, or pinned only), **Background**, **Widgets**, **Lyrics**, **Power** (quit).
2. **Category pills** — All, Pinned, Browsers, Dev & AI, Social, Media, Games, Tools, and **+ Add app**. Click a pill to filter the grid.
3. **App grid** — 5×5 tiles per page. Left-click launches, right-click opens the tile menu, mouse wheel or `←` `→` flips pages, and the page dots sit under the grid.
4. **Now Playing widget** — album cover, title, artist and working prev / play-pause / next buttons. Click the card to open the full lyrics layer.
5. **Widgets column** — weather (wttr.in, no API key), clock with seconds, date. Left column collapses with the **Widgets** chip.
6. **Right column** — a rotating quote card, Discover Apps, and battery level.

The glass panel is a layered window over your desktop: the background you see behind the icons is the live wallpaper (or the bundled artwork, as in this shot) showing through a translucent scrim — the corners are real transparency, masked per pixel by an anti-aliased rounded rectangle.

## How the Now Playing layer looks

<img src="docs/anatomy-lyrics.png" alt="The Now Playing layer, annotated" width="100%">

1. **Home** — back to the grid. `Esc` or a click on empty space does the same; `Esc` again closes the pad.
2. **Auto-open** — when on, the layer opens itself whenever a track is playing and the pad is open. Off by default (`AutoLyrics`).
3. **The record** — album art centre-cropped onto a grooved vinyl disc, spinning while the track plays; title, artist and album sit beneath it.
4. **Lyrics** — the current line is large and karaoke-swept left to right as it plays; lines above shrink and fade, upcoming lines wait dimmer below. Unsynced tracks are labelled *UNSYNCED — shown in order, not timed to this version* instead of sweeping against the wrong timing.
5. **Transport + Loop** — prev / play-pause / next, then the **Loop** toggle: Off → Loop all → Loop one → Off, pushed to the player through Windows SMTC. It lights in the album accent when a loop is active. `Space` toggles play/pause, `R` cycles loop.
6. **Lyric offset** — nudge lyrics ±0.5 s per click (`-15 s` … `+15 s`). The value belongs to the track that is playing: a track with its own offset shows the label in the accent colour, and a click on the label returns it to the shared base (`LyricsOffset` in settings). `[` and `]` on the keyboard do the same.
7. **Progress bar** — elapsed and total time for the current track.

Everything behind the text is the desktop showing through: the layer is not an opaque slab. Its base is a gradient tinted from the album art, with a slow aurora, drifting dust and a flare on every line change.

## More screenshots

| Grid — bundled artwork background | Now Playing layer — live wallpaper behind the glass |
| --- | --- |
| ![Grid](docs/screenshot-grid.png) | ![Now Playing](docs/screenshot-now-playing.png) |

## Install

1. Download [`LaunchpadSetup.exe`](https://github.com/IshtarEl/launchpad/releases/latest).
2. Run it. Per-user install — no admin prompt.

The installer:

- puts the app in `%LOCALAPPDATA%\Programs\Launchpad`
- creates Start Menu shortcuts (**Launchpad**, **Uninstall Launchpad**) and a Desktop shortcut
- starts it with Windows (`HKCU\...\Run`, `--boot` — hidden at login)
- registers an entry in **Settings › Apps › Installed apps**

Silent install: `LaunchpadSetup.exe /S`

Shortcuts run `Launchpad.exe --show` (open the pad immediately); the boot entry runs `--boot` (stay hidden until triggered). Both reuse the single running instance.

## Controls

| Action | Input |
| --- | --- |
| Open / close | **Middle mouse button** (anywhere) |
| Open | **Right-click in the middle of the screen** (middle 40 % × 40 % of the working area) |
| Open | **Tap** on a touch screen or pen digitizer |
| Open | **Tray icon** or the **Launchpad** shortcut |
| Close | `Esc`, click empty space, or middle-click again |
| Search | click the search pill and type; `Enter` launches the top match |
| Navigate pages | mouse wheel, `←` / `→`, or the page chevrons |
| Open an app | left-click its tile |
| App menu | right-click a tile → Open, Remove from Launchpad, Open file location |
| Add apps | `+ Add app` pill (multi-select picker) or drag files onto the pad |
| Top bar | Library Mode, Background, Widgets, Lyrics, Power |
| Lyrics layer | `Esc` / Home / empty click → back to grid · `Space` play/pause · `R` cycle loop · `[` `]` lyric offset |

Everything is clickable while open; while closed the app is click-through and never takes focus. A plain left click in the middle of the desktop does **not** open it, and a right-click outside the middle zone stays a normal desktop right-click.

On a precision touchpad, map a gesture (e.g. three-finger tap) to Middle click in Windows Settings › Bluetooth & devices › Touchpad.

## Now Playing & lyrics

The **Lyrics** tab in the top bar opens a full-pad Now Playing layer inside the launcher: album record, title / artist / album, transport, progress bar and large synced lyrics, on the same frosted glass as the grid. It works with nothing playing too — it then shows *Nothing playing right now*.

Where the data comes from:

- **Track, artist, album, position, duration, album art, repeat mode** — Windows SMTC (System Media Transport Controls), the same source the Windows media overlay uses. Any player that publishes to Windows works: Spotify, browsers, Groove, local players. No tokens, no accounts.
- **Lyrics** — [LRCLIB](https://lrclib.net), free and open. Matching tries an exact signature first (title + artist + album + duration, then the same with the cleaned title, each without the album), then title + artist, then cleaned variants (`feat.`, remix tags, leading artist), then free-text search, then title-only for covers. Candidates are scored on text similarity and duration; synced lyrics beat plain; wrong-length remixes and live versions lose; results that do not match the song are rejected. Plain lyrics and instrumental detection are the fallbacks. Results are cached in `%APPDATA%\Launchpad\lyrics`.
  - Text is compared script-agnostically. Full-width forms and composed kana/Hangul are folded, accents are ignored (`Dernière danse` = `Derniere danse`), and scripts written without spaces (Chinese, Japanese, Korean, Thai, Lao, Khmer, Myanmar) fall back to character-bigram similarity.
  - Version markers are stripped in any script, in ASCII or full-width brackets: `(Live)`, `- Remastered 2011`, `（カバー）`, `[日本語版]`, `- ライブ`, `(라이브)`, `(Ремикс)`, `(En Vivo)`.
  - A romanized database title still matches an original-script track when the artist name matches and the length agrees (`تملي معاك` → `Tamally maak`, `Lemon` → `レモン`).
  - Bilingual uploads that stack a translation on every timestamp rank below single-language entries; the search keeps going for a synced record even when the exact-signature lookup only has plain lyrics.
  - LRC parsing honours `[offset:ms]`, detects `[mm:ss:xx]` colon-hundredths per file, tolerates a BOM and skips metadata tags.

Details:

- The lyric timeline runs on its own playback clock: position comes from SMTC anchored to its `LastUpdatedTime` and playback rate, is re-read twice a second while the layer is open, is extrapolated between polls, and re-anchors on seek or loop. Small disagreements blend in; a real jump snaps.
- Album art is retried for a few seconds after a track change (players publish the thumbnail a moment after the title) and again when the layer opens.
- The layer base is a dynamic gradient tinted from the album art: the accent sweeps across the pad into the deep tone. Behind the lyrics: slow aurora, drifting dust, a spinning record, and a flare on every line change.
- If the exact recording is missing (a cover, a remix, a "Female Version"), the layer shows the plain lyrics it can find and labels them **UNSYNCED — shown in order, not timed to this version**.
- The live wallpaper's audio (Lively / mpv session) is muted through Windows Core Audio while the layer is open and restored the moment it closes. A marker file (`%APPDATA%\Launchpad\wallpaper-muted.flag`) means a crash while open is healed on the next start.
- While visible the layer runs a smooth animation loop (~30–40 fps, 1 ms timer resolution); when the pad closes the timer stops and memory is released. `--npdemo` paints the layer with a demo track for screenshots.

## Live wallpaper

The pad never draws its own wallpaper on top of yours. It mirrors the desktop wallpaper host (`WorkerW` / `SHELLDLL_DefView`) with a DWM thumbnail, so Lively (or anything else) keeps playing underneath and the pad stays a read-only window.

Background menu:

- **Live wallpaper (Lively)** — the real desktop, live and animated, behind a transparent scrim
- **Built-in artwork** — opaque bundled artwork
- **Choose image…** — any picture file
- **Current desktop wallpaper** — the static Windows wallpaper
- **Desktop snapshot (blurred)** — a frozen blurred copy of the desktop

The backdrop re-attaches automatically if the wallpaper host restarts.

## Footprint

| State | Working set | CPU |
| --- | --- | --- |
| Hidden | ~5 MB | 0 % |
| Grid open | ~70 MB | ~3 % of one core (one clock redraw per second) |
| Lyrics layer animating | ~90 MB | ~10–13 % of one core |

On close the frame bitmap is freed and the working set is trimmed (`EmptyWorkingSet`). There are no timers and no redraws while hidden.

## Build from source

Toolchain: the C# 5 compiler that ships with Windows (`.NET Framework 4.x`). No SDK, no NuGet, no admin.

```bat
tools\build.cmd          :: src\*.cs  -> build\Launchpad.exe
tools\build_setup.cmd    :: installer\Setup.cs + payload -> dist\LaunchpadSetup.exe
```

The built `Launchpad.exe` is a single self-contained file: icon, manifest and fallback artwork are embedded, and the only references are .NET Framework assemblies that ship with Windows plus the WinRT metadata already present on Windows 10/11. Copy the one `.exe` anywhere and run it.

**Requirements:** Windows 10 1809+ or Windows 11, x64 or x86, .NET Framework 4.8 (stock on Windows 10/11).

## Project layout

```
src/
  Program.cs            single instance, --boot / --show, global middle-click hook (WH_MOUSE_LL)
  LaunchpadForm.cs      the pad: layout, layered rendering, hit-testing, actions
  NowPlayingLayer.cs    now-playing / lyrics layer (partial LaunchpadForm): render loop, vinyl, lyrics
  LiveBackdrop.cs       finds the wallpaper host and mirrors it with DwmRegisterThumbnail
  AppLibrary.cs         Start Menu / AppX scan, shortcut resolution, categorisation
  Media.cs              now playing via Windows SMTC (track, art, transport, repeat)
  Lyrics.cs             LRCLIB search, candidate scoring, synced / plain fallback
  WallpaperAudio.cs     WASAPI session mute for the live wallpaper while the layer is open
  Ui.cs                 fonts, rounded shapes, vector glyphs, shadowed text
  Weather.cs            weather widget (wttr.in)
  Settings.cs           INI settings in %APPDATA%\Launchpad\settings.ini
  Native.cs             P/Invokes
assets/                 app icon and bundled artwork
installer/Setup.cs      per-user installer / uninstaller; embeds payload, icon and README
tools/                  build scripts and icon / background generators
build/app.manifest      DPI awareness and Windows version manifest
```

## Notes

- **Settings:** `%APPDATA%\Launchpad\settings.ini` — pinned apps, background mode, widgets, library mode, auto-open lyrics, lyric offset (base `LyricsOffset`, per-track overrides in `TrackOffsets`).
- **Uninstall:** Settings › Apps › Launchpad › Uninstall, the **Uninstall Launchpad** shortcut, or `"%LOCALAPPDATA%\Programs\Launchpad\Uninstall.exe" /S`. Removes program files, shortcuts, startup entry, uninstall key and settings.
- **Touch:** a promoted-touch tap anywhere opens the pad; a precision-touchpad tap mapped to middle click works the same.
- The click that opens the pad can never close it: the tail of the trigger gesture is swallowed by the hook and the pad ignores mouse-down for its first 320 ms. The open state is read from the window itself, so the trigger cannot get stuck.

## About

This project was **built by an AI agent** — design, C# source, installer, build scripts and this document — working alongside a human operator who set the brief, tested each build on real hardware and called the shots. It is a first Git repository, written to be read: small files, no dependencies, one job per file.

## License

No licence file. **Free to use** — copy it, change it, ship it, no attribution needed, no strings attached.
