# History

## 1.2.1 · 2026-12-15

- **Fixed playback getting stuck on pause, seek, or track end.**
  - Resuming after pausing could stall forever when the audio device buffer was completely full: the render thread skipped restarting WASAPI, and subsequent seeks or track switches skipped resetting the stopped device buffer.
  - Fixed pausing while buffering or at the end of a track, short tracks under 1024 frames hanging before start, driver stalls while draining at track end, a `Seek()` race that could interrupt its own ffmpeg restart, and stale end-of-track markers carrying across track changes.
  - Clicking Play/Pause while a track is still opening (such as on startup resume) now toggles whether it starts paused, and restoring from the mini player no longer bounces back if an off-screen position or minimize resize occurs.

## 1.2 · 2026-12-03

- **Install Everything from Xilonen.** *Menu › Tools › Install Everything* downloads the newest portable Everything from voidtools.com into `tools\everything` and starts it. The "Everything isn't installed" message in the search panel offers the same button. An Everything you installed yourself is still found and used as before.
  - Like any Everything without its service, the portable copy may ask for administrator rights when it starts, to read the NTFS drive index.
  - *Update Everything* keeps its settings and index, and closes the running copy first.
- **Install all tools at once.** *Menu › Tools › Install all missing tools* fetches yt-dlp, ffmpeg, Deno and Everything one after another after a single confirmation, with overall progress in the status bar. When nothing is missing it becomes *Update all tools*.
- **Tool installs no longer fail with "Access denied"** when antivirus is still scanning the files it just unpacked (seen with ESET: every install failed on the final step). The last step now waits for the scan.
- The exe now reports its version (1.2) in its file properties.

## 1.1.1 · 2026-11-29

- **Downloads no longer fail with "Illegal characters in path".** The yt-dlp file-name template was run through a Windows path API that rejects the `|` in it, so every service download failed before it started. Names from the web and from imported sheets are now handled without those APIs everywhere (downloads, tag reading, Excel/M3U import, Internet Archive albums).
- **Downloads recover on their own.** If the decorated file name or embedding tags and cover fails, the download quietly retries with a plain file name. A file that arrived counts as done even if a finishing step complained.
- Excel/M3U rows whose paths contain unusual characters are kept instead of dropped.

## 1.1 · 2026-11-28

- **Downloads.** Online tracks have a ↓ button on their row in playlists and search results; the context menu also offers *Download with video* and *Cancel*.
  - Two downloads run at a time, with progress shown on the row.
  - yt-dlp fetches service links (M4A, with tags and cover when ffmpeg is present); direct streams download over HTTP.
  - A finished file replaces the link in every playlist, and its saved sections move along. The link is kept in the new **Origin** column (also in the Excel export) and can be opened from the menu.
  - The folder defaults to `Music\Xilonen` and is set in *Menu › Online*.
- **Higher-quality video.** Frames decode at the size they are shown, so full screen is sharp, using Lanczos scaling at the video's own frame rate (up to 60; ffprobe reads it for local files).
  - Stretching between resizes is smooth.
  - Online video defaults to 1080p, with options up to 4K.
- **Video control bar.** It has play/pause, a progress bar with the A-B flags and section ticks, and the time.
  - Click the time to copy it, or to copy a link that opens at this moment.
  - A **go to** field takes `1:23`, `83`, `1:02:03`, `+10` or `-30`; **Ctrl+G** opens it.
  - In full screen the bar floats over the picture and hides itself.
- **More search results.** The default is 50 per search (25–200 in the menu), a *More results* button loads up to 300, and Audius now returns the requested amount.
  - *All online* searches YouTube, YouTube Music, Audius and the Internet Archive, without duplicates.
- **SoundCloud and Bandcamp removed from search.** Their links still play when pasted.

## 1.0 · 2026-11-28

First release.

- **Engine.** A single portable exe on the in-box .NET Framework 4.8. Media Foundation decodes most formats in-process, with ffmpeg as a fallback. Playback is gapless WASAPI on an MMCSS thread.
- **Aurelia EQ, integrated.** The 20-band parametric EQ with Mid/Side, limiter and analyzer. Presets are shared with Aurelia.ini and imported on first start.
- **Search.** Everything over its IPC, with a library-folder fallback. Online search covers YouTube, YouTube Music, Audius, Internet Archive, Niconico and Bilibili, and any yt-dlp link or direct stream can be pasted.
- **Playlists.** Mixed local and online tabs with drag & drop and a filter. They save to and import from Excel (.xlsx, any sheet with a link/path column) and M3U.
- **A-B repeat.** Sample-accurate, with draggable flags, 50 ms nudges, and named sections that follow a track everywhere.
- **AIMP-style window modes.** Compact and mini player (snaps to edges, auto-hides at the top edge); minimize to taskbar, tray or mini; tray icon, taskbar thumbnail buttons and global media keys.
- **Embedded video.** The picture is synced to the audio, with full screen.
- **Logo.** The 4-colour cat logo (ink, amber, cream, coral) with a transparent background, made by `tools/LogoTool.cs`.
