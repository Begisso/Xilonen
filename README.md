# Xilonen

<img src="assets/xilonen.png" width="96" align="right" alt="Xilonen logo">

A light, portable music player for Windows 10/11 with the **Aurelia** parametric EQ built in. It searches your drives with **Everything** and streams from **YouTube, YouTube Music, Audius, the Internet Archive and other services** into the same mixed playlists. Online tracks can be downloaded in one click. Playlists save to and import from **Excel (.xlsx)**.

It is one ~0.6 MB exe with no installer. It runs on the .NET Framework 4.8 that ships with Windows.

![Xilonen](docs/screenshot.png)

## Features

- **Aurelia EQ, integrated.** The 20-band parametric EQ from [Aurelia](https://github.com/Begisso/Aurelia) runs inside the player:
  - Bell, shelves, 6–96 dB/oct cuts, notch, band-pass and tilt filters, each on stereo or Mid/Side.
  - A look-ahead limiter and a pre/post spectrum analyzer.
  - Presets use exactly Aurelia's `.ini` format. On first start, Xilonen imports the presets of an installed Aurelia automatically.
  - Press **E** to open it; right-click the EQ button to bypass it.
- **Local files.** Most formats decode in-process with Media Foundation: MP3, AAC/M4A, FLAC, ALAC, WAV, WMA, and the audio of MP4/MKV. Ogg Vorbis, Opus, APE, WavPack, DSD and the rest go through ffmpeg.
- **Everything search.** It talks to voidtools Everything over its IPC directly; `es.exe` and the SDK DLL aren't needed. Without Everything it searches your library folders instead.
- **Online search & listen**, mixed freely with local files in one playlist:

  | Service | How |
  |---|---|
  | YouTube, YouTube Music, Niconico, Bilibili | yt-dlp |
  | Audius | open API |
  | Internet Archive | open API (albums expand into tracks) |
  | Any other page yt-dlp supports, direct stream URLs | paste the link (Ctrl+L) |

  - Searches return 50 results by default (up to 200), and **More results** loads up to 300.
  - "All online" searches YouTube, YouTube Music, Audius and the Internet Archive at once, without duplicates.
  - Double-click a result to listen; the results then play in order.
  - Drag results into a playlist, or press **Ins** to add them.
  - SoundCloud and Bandcamp are not search sources, but their links still play when pasted.
- **Downloads.** Every online row has a **↓** button; the context menu also offers **Download with video** and **Cancel**.
  - Files go to `Music\Xilonen` (set in **Menu › Online**), two at a time, with progress shown on the row.
  - yt-dlp fetches service links as M4A with tags and cover (when ffmpeg is present); direct streams download over HTTP.
  - When a download finishes, the playlist entry becomes the local file. The original link is kept in the *Origin* column and opens from the menu.
- **Playlists.** Tabs, drag & drop (files, folders, links), a type-to-filter box, sort and de-duplicate. They autosave.
- **Excel playlists.** Save one playlist or all of them (one sheet each), and import any `.xlsx`. Columns are matched by name, and Excel's own shared-string sheets work. M3U/M3U8/PLS are supported too.
- **Repeat parts of a track (A-B).** Press **[** and **]** or use the A/B buttons, then drag the flags on the seek bar. You can fine-tune A and B in 50 ms steps and save regions as named **sections**. Sections stick to the file or link everywhere and travel inside the Excel export. Loops are sample-accurate.
- **Gapless playback.** The next track is pre-buffered. Repeat-one and A-B loops are gapless too.
- **AIMP-style window modes:**
  - **Compact (Ctrl+K)** shows only the player strip.
  - **Mini player (Ctrl+M)** is a small always-on-top strip. It snaps to screen edges and, when docked at the top edge, slides away until the mouse touches the edge.
  - **Minimize** goes to the taskbar, the tray or the mini player.
  - There is a tray icon, taskbar thumbnail buttons with progress, and global media keys.
- **Video.** With the embedded video window on (**V**), video files and YouTube/Niconico/Bilibili videos show their picture next to the playlist, kept in sync with the audio.
  - It has its own control bar: play/pause, a progress bar with the A-B flags, and the time. Click the time to copy it, or to copy a link that opens at this moment.
  - A **go to** field jumps to a typed time (`1:23`, `83`, `1:02:03`, `+10`, `-30`); **Ctrl+G** focuses it.
  - Frames decode at the size they are shown (sharp in full screen), with Lanczos scaling at the video's own frame rate (up to 60).
  - Online video defaults to 1080p (up to 4K in **Menu › Video**).
  - Double-click or **F11** for full screen, where the bar floats and hides itself.
  - With the window off, only audio is fetched and decoded.

  ![Video window](docs/video.png)

### Built to be light

- Native WinForms, owner-drawn controls, and virtualized lists that paint only visible rows.
- Decoding runs in-process. The audio path is a lock-guarded ring buffer feeding an event-driven WASAPI stream on an MMCSS "Pro Audio" thread, with no allocations while playing.
- Timers stop when the window is hidden. The EQ analyzer runs only while it is visible.
- Tags are read on a low-priority thread.
- Helper processes (yt-dlp, ffmpeg) run in a kill-on-close job, so they never outlive the player.

## Optional helpers

Local MP3/FLAC/AAC/WAV playback needs nothing extra. Install these only for what you need (**Menu › Tools**), or all at once with **Install all missing tools**. Each downloads from its official release into `tools\` next to the exe:

| Tool | Needed for |
|---|---|
| **yt-dlp** | YouTube, YouTube Music, Niconico, Bilibili and any other yt-dlp site (search, playback and downloads) |
| **ffmpeg** | Opus/Ogg/APE/WV/... files, HLS streams, and the video window |
| **Deno** | yt-dlp uses it to solve YouTube's JavaScript checks |
| **Everything** | instant search of all your drives (the portable version from [voidtools.com](https://www.voidtools.com)) |

Copies already on your `PATH` are used automatically, and so is an Everything you installed yourself.

Some services block certain regions or networks. **Menu › Online › Proxy** applies to searches, yt-dlp and ffmpeg (socks proxies apply to yt-dlp only).

## Excel format

`Save playlist as Excel` writes one sheet per playlist with a frozen header row and an autofilter:

| # | Title | Artist | Album | Duration | Source | Location | Video | Sections | Origin |
|---|---|---|---|---|---|---|---|---|---|
| 1 | Track | Artist | Album | 3:51 | YouTube | https://www.youtube.com/watch?v=… | yes | `Intro@0:00.00-0:15.50; Solo@2:01.00-2:30.25` | |
| 2 | Song | Artist | | 4:05 | Local | D:\Music\Xilonen\Artist - Song [id].m4a | | | https://www.youtube.com/watch?v=… |

*Origin* is the link a downloaded file came from.

For import, only a column with paths or links is required. It is found by a header such as *Location / Path / URL / File / Link*, or by its content. Other columns are optional and matched by name. Durations may be Excel times, `m:ss` text or seconds. Every sheet becomes a playlist tab.

## Keyboard

| Keys | Action |
|---|---|
| Space · Ctrl+←/→ · ←/→ (Shift: 1 s) | play/pause · previous/next · seek 5 s |
| Ctrl+G | go to a time (`1:23`, `83`, `+10`, `-30`) |
| [ · ] · L · Ctrl+B | set A · set B and loop · loop on/off · save section |
| Ctrl+↑/↓ · M · S · R | volume · mute · shuffle · repeat (off / all / one) |
| E · V · F11 | EQ · video window · full-screen video |
| Ctrl+K · Ctrl+M | compact · mini player |
| Ctrl+F · Ctrl+E · Ctrl+L | filter playlist · search · add link |
| Ctrl+O · Ctrl+I · Ctrl+S · Ctrl+T | open files · import Excel/M3U · save as Excel · new playlist |
| Enter · Del · Ctrl+A · Ctrl+V | play · remove · select all · paste files/links |

## Files

Settings (`Xilonen.ini`, which includes the EQ presets), playlists (`Playlists\*.xpl`), saved sections (`sections.tsv`) and `tools\` live next to the exe. If that folder is read-only, they go to `%APPDATA%\Xilonen` instead. Use `--data <folder>` for a separate profile.

## Build

```
powershell -ExecutionPolicy Bypass -File build.ps1                  # -> dist\Xilonen.exe
dist\Xilonen.exe --selftest [--online]                             # -> dist\Xilonen-selftest.log
dist\Xilonen.exe --screenshot <folder>                             # renders the UI to PNGs (muted demo)
powershell -ExecutionPolicy Bypass -File build.ps1 -Source cat.png  # regenerate the 4-colour logo
```

The build uses the C# compiler (Roslyn) of any installed .NET SDK 6+, targeting the in-box .NET Framework 4.8. The exe itself needs no SDK.

`tools\LogoTool.cs` makes the logo: it removes the background and maps the image to four colours (ink, amber, cream, coral).

## Layout

```
src/Aurelia/   EQ DSP, curve editor and widgets, vendored from Aurelia (IEqHost replaces its Controller)
src/Audio/     WASAPI playback engine, Media Foundation + ffmpeg decoders, video
src/Core/      model, playlists (xpl/xlsx/m3u), settings, tags, Everything, online services, downloads, tools
src/UI/        main window, playlist/search/sections/EQ/video panels, mini player, taskbar
```

`HISTORY.md` is the changelog. `.claude/skills/xilonen/SKILL.md` holds notes for AI-assisted work on the code: build and test commands, threading rules, and known pitfalls.

## Credits

- EQ: [Aurelia](https://github.com/Begisso/Aurelia).
- Online extraction: [yt-dlp](https://github.com/yt-dlp/yt-dlp).
- Decoding of extra formats and video: [FFmpeg](https://ffmpeg.org) builds from yt-dlp/FFmpeg-Builds.
- YouTube JavaScript checks: [Deno](https://deno.com).
- File search: [Everything](https://www.voidtools.com) by voidtools.

The helpers are downloaded on request, not bundled.
