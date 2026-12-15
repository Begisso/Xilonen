---
name: xilonen
description: Working on Xilonen (this repo) - the portable WinForms music player with the vendored Aurelia EQ, Everything search, yt-dlp/ffmpeg online sources, Excel playlists, A-B sections, mini player and video. Load before changing, building, testing or releasing anything in this repository; it holds the build/test commands, the threading rules and the pitfalls already paid for.
---

# Xilonen - project skill

## Build, test, look

```
powershell -ExecutionPolicy Bypass -File build.ps1              # -> dist\Xilonen.exe (~0.6 MB)
dist\Xilonen.exe --selftest [--online]                          # -> dist\Xilonen-selftest.log, exit 0 = all pass (46 with --online)
dist\Xilonen.exe --screenshot <dir>                             # off-screen PNGs of full/sections/video/compact/mini (muted, throwaway profile)
dist\Xilonen.exe --data <dir>                                   # separate profile (use for smoke tests; never touch the user's real ini)
powershell -ExecutionPolicy Bypass -File build.ps1 -Source <img> # regenerate assets\xilonen.png/.ico (tools\LogoTool.cs)
```

- The compiler is Roslyn from the newest .NET SDK (`dotnet <sdk>\Roslyn\bincore\csc.dll`), targeting the in-box **.NET Framework 4.8** (`/nostdlib` + Framework64 refs). Modern C# is fine. Avoid APIs the 4.8 BCL lacks: `Math.Clamp`, `Dictionary.GetValueOrDefault`, `string.Contains(char)`, `Span`, `HttpClient` (not referenced; use `Net`).
- No NuGet and no extra DLLs. The exe must stay single-file portable. XLSX, JSON, Ogg tags, Everything IPC and the Media Foundation interop are hand-written for that reason.
- After UI changes, run `--screenshot` and look at the PNGs. After engine changes, `--selftest` (the engine test plays muted through the real default device).
- Smoke test of the real startup: start with `--data <scratch dir>`, wait about 4 s, `CloseMainWindow()`, expect exit 0 and no `Xilonen.log`. Idle CPU should stay around 20 ms per 5 s.

## Layout

| Path | What |
|---|---|
| `src/Aurelia/` | EQ vendored from github.com/Begisso/Aurelia: Dsp, Model, EqView, Widgets, Theme, Native, WaveFormat |
| `src/Audio/` | `Engine.cs` (feeder + render threads), `Decoders.cs` (MF + ffmpeg + resampler), `MediaFoundation.cs`, `Video.cs` |
| `src/Core/` | Model, Settings (ini, Aurelia-compatible EQ sections), PlaylistIO (xpl/xlsx/m3u + SectionStore), Xlsx, Json, Tags, Tools, Online, Everything, Downloads, Player |
| `src/UI/` | MainForm, PlayerBar, TrackList, SearchPanel, Panels (tabs/sections/EQ drawer/status), VideoPanel, MiniPlayer (+ taskbar buttons), Controls |

Vendored-Aurelia changes are deliberately minimal:
- `EqView` uses `IEqHost` instead of Aurelia's `Controller`.
- Theme accent is amber, and `AppIcon` was removed.
- `Segmented` uses `Theme.AccentBg`.
- `WidgetHost.OnPaint` calls `base.OnPaint` so `Paint` handlers run.

Keep further edits there small and commented.

## Rules that keep it working

- **Create Media Foundation decoders on MTA threads** (`Task.Run`), never on the STA UI thread. An STA-created source reader called from the feeder thread deadlocks, because the STA thread doesn't pump messages while it waits.
- **Engine commands:** `Post(command)` first, then `decoder.Interrupt()`. Interrupt kills the ffmpeg pipe, so call it only when the command re-launches or replaces the decoder. `SetLoop` must not interrupt.
- **The ring carries timeline markers** (track start, time jump, end). Position and track changes come from the marker at the *heard* frame (read position minus queued device frames). Always call `client.Reset()` when `ringGen` changes (even if `!started` from a pause), and restart `pad > 0` on unpause before checking `avail <= 0`, or a full stopped WASAPI buffer deadlocks forever. At the end the render thread stops feeding silence (including short tails via `HasEndMarker`) and lets the device drain (with a drain-stall guard); padding with silence keeps the end from ever being reached. A `SetNext` that arrives after the decoder's EOF but before the end is heard replaces the end marker (`TryResumeWithNext`), which keeps gapless playback for short tracks.
- **Video** is slaved to the audio clock (`Engine.PositionFor(token)`). A big clock jump (A-B loop, seek) restarts ffmpeg. The decode size equals the surface size, and the full-screen bar overlays the picture so the surface doesn't resize.
- **WinForms:** `Control.Visible` reads false until the form is shown, so don't infer state from it during `Start()` (re-activate things in `OnShown`). Private members named `Visible` hide `Control.Visible`; the list controls use `VisibleRows`.
- **XmlReader:** `ReadElementContentAsString()` already advances past the end tag. Loops must not call `Read()` again after it, or `</si>`/`</c>` get skipped. See `Xlsx.ReadShared`/`ReadSheet`.
- **Never pass yt-dlp templates, URLs, or names from the web or imported sheets through `System.IO.Path`** (`Combine`, `GetExtension`, `GetFileName*`, `IsPathRooted`, ...). On .NET Framework these throw "Illegal characters in path" on `| " < >`. That is how `Path.Combine(folder, "%(…|Unknown)s…")` broke every yt-dlp download. Use `Fs.Name/Ext/Stem/IsRooted` and plain string joins; `SelfTest.TestPaths` guards this.
- **Downloads must not fail for cosmetic reasons.** The nice file name with tags and cover is tried first, then a plain `%(id)s.%(ext)s` retry without embedding. A file that exists counts as success even if yt-dlp's post-processing complained (it is found via the printed `XFILE`, or by id).
- **Child processes** (yt-dlp, ffmpeg, ffprobe) go through `Proc.Info` (UTF-8, quoting, PATH with tools) and `ChildProcesses.Adopt` (kill-on-close job).
- **Everything is never a child process.** It is a long-running indexer the user keeps; `EverythingClient.Start` launches it with `-startup`, not adopted. An installed Everything (found by `FindInstall` via the registry and Program Files) always wins over the portable `tools\everything\Everything.exe`, and Xilonen offers no install item for it (`Tools.CanInstall`). Replacing the portable copy sends it `-exit` first and carries `Everything.ini`/`Everything.db` over.
- **Tool installs** go through `Tools.InstallNow` (download to `<folder>.download.zip`, unpack to `<folder>.new`, swap). `InstallMany` runs them one after another for *Install all*; voidtools has no "latest" URL, so `ParseEverythingZip` reads the downloads page (stable `Everything-x.x.x.x.x64.zip` only) with `EverythingFallbackUrl` as backup. Keep the fallback build current when touching this.
- **Antivirus holds fresh files.** On the dev machine ESET Security keeps newly unpacked exes open for ~5 s on D: (not in %TEMP% on C:), so an immediate `Directory.Move` of the staging folder fails with "Access denied". Every folder swap goes through `Tools.MoveDir` (retries up to 30 s). Test installs next to the exe, not in %TEMP%, or this hides.
- **Source text:** keep icon glyphs as `\uE7xx` escapes. Tools that write files may turn `\u` escapes into raw private-use characters; re-escape them (PUA and control chars) before committing.

## Environment facts (as of 2026-11)

- yt-dlp 2026.x needs a JS runtime for full YouTube support: Deno, installable in-app, found via the child process's PATH.
- From the developer's network, Bandcamp answers with a JS bot challenge (Fastly `/_fs-ch-`), and DuckDuckGo/Bing scraping is unusable. **SoundCloud and Bandcamp were removed as search sources at the user's request.** Their links still resolve through yt-dlp.
- Audius search supports `limit`/`offset` (the default is only about 10 results). Internet Archive uses `advancedsearch.php` plus `/metadata/{id}`.
- Running downloaded binaries (yt-dlp/ffmpeg) was blocked in the agent sandbox. The yt-dlp, ffmpeg, video and download paths are written to their documented interfaces but have not been executed here; verify them on a real machine first when touching them.
- Everything isn't installed on the dev machine. The IPC reply parser is unit-tested against the documented `EVERYTHING_IPC_LISTW` layout only. The portable install path (look-up, download, unpack) is covered by `--selftest --online`; the downloaded Everything.exe itself was not run here.
- voidtools.com/downloads answers plain requests (no bot challenge) as of 2026-12; newest stable then was 1.4.1.1032.

## Privacy

The repo is the user's (github.com/Begisso/Xilonen; commit as `Begisso <56500027+Begisso@users.noreply.github.com>`). Keep screenshots and test data neutral: no local paths, usernames, or names taken from the user's disks.

## History

- **2026-11-28 · 1.0**: first build.
  - Native single-exe player; Aurelia EQ integrated (presets auto-imported from Aurelia.ini).
  - MF and ffmpeg decoding, gapless WASAPI engine, A-B loops and saved sections.
  - Everything IPC with a library-index fallback; online search (YouTube, YouTube Music, Audius, Internet Archive, Niconico, Bilibili).
  - Excel/M3U playlists; full, compact and mini window modes, tray, taskbar buttons, media keys; embedded video.
  - 4-colour cat logo made from the user's image.
- **2026-11-28 · 1.1**:
  - One-click downloads with an *Origin* column.
  - Higher-quality video: native fps, Lanczos, display-size decode, 1080p default.
  - Video control bar with a go-to timestamp field, copy time / timestamped link, and Ctrl+G.
  - More results: 50 by default, a "More results" button, and a deduped "All online".
  - SoundCloud and Bandcamp search removed.
- **2026-11-29 · 1.1.1**: the user reported "Download failed: Путь содержит недопустимые знаки" (Illegal characters in path).
  - Cause: `Path.Combine` on the yt-dlp `-o` template, which contains `|`.
  - Fixed, plus never-throwing `Fs` helpers wherever external names flow (tags thread, imports, archive names) and the self-healing download retry. Self-test is now 53 checks.
- **2026-12-15 · 1.2.1**:
  - Fixed playback getting stuck after pause/resume (full WASAPI buffer skipping `client.Start()` and `client.Reset()` when `started == false`), short `< 1024`-frame tracks hanging, drain stalls, `Seek()` interrupting its own feeder restart, stale `End` markers, `Loading` state play/pause/cancel edge cases, and mini-player restore bounce. Self-test adds 7 engine regression checks (58 offline).
- **2026-12-03 · 1.2**:
  - Everything as a fourth tool: *Install Everything* puts the portable build from voidtools.com in `tools\everything` and starts it; the search panel's "isn't installed" button uses it.
  - *Install all missing tools* / *Update all tools*: one confirmation, sequential installs, overall progress.
  - Fixed: every tool install failed at the final rename under ESET (AV lock on fresh files); `MoveDir` retries.
  - Assembly version now follows the release (1.2.0.0); it had stayed at 1.0.0.0 through 1.1.1.
