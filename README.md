<img src="assets/brand/clipt-128.png" width="96" alt="Clipt logo">

# Clipt

**Clip it.**

Clip your game or desktop, like ShadowPlay: press **Alt+Z** and the last 60 seconds (video + sound) are saved as a clip on your PC. Then trim, cut, crop, set the volume per track and export — as the original or as a **20 MB version** for Discord (or any other limit you set).

## Install

1. Download **`Clipt-win-Setup.exe`** from the [latest release](https://github.com/Tim-Bolhoeve/Clipt/releases/latest).
2. Run it. Windows may warn you ("Windows protected your PC") because Clipt isn't signed: click **More info → Run anyway**. You only see this once; updates don't show it.
3. Clipt installs itself (no admin rights needed) and opens. The Clipt icon sits in the system tray (bottom right, maybe under the ^ arrow).

From then on Clipt starts with Windows (you can turn that off in Settings) and keeps itself up to date: when you open Clipt and there's a new version, you get a popup with **Update** or **Later**.

**Uninstall:** Settings → About Clipt → **Uninstall Clipt**, or `Uninstall.exe` in the install folder (`%LOCALAPPDATA%\Clipt\current`), or Windows Settings → Apps. Your clips stay.

## Use

- **Alt+Z** — save a clip (last 60 s; adjustable). Click the notification to edit it.
- **Double-click the tray icon** — open Clipt: your clips, the editor and the settings.
- Clips go to `<main folder>\Clipt\<game>` (by default your Videos folder; change it in Settings).
- Editor: space = play/pause, `I`/`O` = start/end, `S` = cut, `Del` = remove piece, `C` = crop, `Ctrl+Z` = undo. Drag a cut line to move it; right-click the timeline for more.
- **Video editor** (sidebar) — make one video out of several clips: drag clips onto the timeline (or double-click them), on as many video and audio tracks as you like. `Ctrl+C`/`Ctrl+V` = copy/paste at the playhead, `S` = cut, `Del` = delete, `Ctrl`+wheel = zoom, `Alt`+click = only the picture or only the sound. The highest video track is shown, all audio tracks are mixed.
  - **Effects** (right of the preview) work on the selected pieces: speed / slow motion, fade in and out (picture and sound), crossfade between two pieces, volume, color looks, zoom, mirror, text, vignette and cinema bars. You can also drag the dots on a selected piece to fade it.
  - **♪ Music** puts your own music under the video. Right-click the timeline to copy effects to other pieces or to close all gaps.
- Export asks where to save the file and puts it on your clipboard right away (paste into Discord with Ctrl+V).
- The app is in English by default; switch to Nederlands under Settings → Appearance → Language / Taal. Light and dark theme follow Windows.

## Good to know

- Works with NVIDIA and AMD graphics cards (hardware encoder), Windows 10 and 11.
- Protected video (Netflix, Prime Video, Disney+ …) records as black; that's on purpose.
- **Audio** (sidebar) — every channel (Game, Chat, Media, Aux, Microphone) becomes its own track in your clips, so you can make each one louder, quieter or mute it in the editor. Discord goes to Chat, browsers and Spotify to Media, everything else to Game; drag an app to another channel, or to *Not recorded* to keep it out of your clips.
- **Stats in your clips** (Settings, off by default) — show the fps and/or processor, graphics card and memory use in a corner of your clips. Off costs nothing; on may use a little more of your PC. The fps counts what moves on the recorded screen, up to its refresh rate.
- In the video editor, right-click a clip → *Split sound into channels* to get a track per channel.

---

For development: see `PLAN.md` (in Dutch). Build and run locally with `dev-run.cmd`; make a release with `.\release.ps1 <version> -Notes "..."`.
Clipt includes [FFmpeg](https://ffmpeg.org) (GPL v3, build by gyan.dev) and the [Space Grotesk](https://fonts.google.com/specimen/Space+Grotesk) font (SIL Open Font License).
