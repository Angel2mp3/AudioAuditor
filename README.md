<a id="top"></a>

<p align="center">
  <img src="Logo.png" alt="AudioAuditor Logo" width="120"/>
</p>

<h1 align="center">AudioAuditor</h1>

<p align="center">
  <b>Audit Your Audio with Confidence</b>
</p>

<p align="center">
  <a href="https://github.com/Angel2mp3/AudioAuditor/actions/workflows/regression.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/Angel2mp3/AudioAuditor/regression.yml?branch=main&amp;label=CI" alt="CI status on main"/>
  </a>
  <img src="https://img.shields.io/badge/License-GPLv3-89276f?style=round" alt="GPL-3.0-only"/>
  <a href="https://github.com/Angel2mp3/AudioAuditor/releases">
    <img src="assets/downloads.svg" alt="Downloads"/>
  </a>
  <br/>
  <a href="https://github.com/Angel2mp3/AudioAuditor/releases">
    <img src="https://img.shields.io/badge/GUI-Windows%20%2B%20Linux%20Beta-0060BF?style=round" alt="GUI: Windows + Linux Beta"/>
  </a>
  <a href="https://github.com/Angel2mp3/AudioAuditor/tree/main/AudioAuditorCLI">
    <img src="https://img.shields.io/badge/CLI-Windows%20%2B%20Linux-1B1C31?style=round" alt="CLI: Windows + Linux"/>
  </a>
  <a href="https://ko-fi.com/angelsoftware">
    <img src="https://img.shields.io/badge/Support-Ko--fi-f26b2e?style=round&logo=ko-fi&logoColor=white" alt="Support on Ko-fi"/>
  </a>
</p>

<br/>

<p align="center">
  <b>⭐ Featured & Reviewed By</b>
</p>

<p align="center">
  <a href="https://www.softpedia.com/get/Multimedia/Audio/AudioAuditor.shtml" target="_blank" rel="noopener noreferrer">
    <img src="https://img.shields.io/badge/Softpedia-5%2F5%20editorial%20review-00205C?style=round" alt="Softpedia — 5/5 Editorial Review"/>
  </a>
  <a href="https://bedroomproducersblog.com/2026/07/28/audioauditor/" target="_blank" rel="noopener noreferrer">
    <img src="https://img.shields.io/badge/BPB-Featured%20article-33373A?style=round" alt="Bedroom Producers Blog — Featured Article"/>
  </a>
  <a href="https://fmhy.net/audio#spectrum-analyzers" target="_blank" rel="noopener noreferrer">
    <img src="https://img.shields.io/badge/FMHY-Curated%20listing-6B65AE?style=round" alt="FMHY — Curated Listing"/>
  </a>
</p>

<p align="center">
  <a href="https://trendshift.io/repositories/22767?utm_source=trendshift-badge&utm_medium=badge&utm_campaign=badge-trendshift-22767" target="_blank" rel="noopener noreferrer">
    <img src="assets/trendshift-badge-dark.svg" alt="Angel2mp3/AudioAuditor | Trendshift" width="250" height="55"/>
  </a>
</p>

---

> **Official downloads:** [audioauditor.org](https://audioauditor.org/) and [GitHub releases](https://github.com/Angel2mp3/AudioAuditor/releases). Compare the file’s SHA-256 hash with the matching `.sha256` file on GitHub. Forks and source builds are welcome.

---

## 📑 Table of Contents

<p align="center">
  <a href="#overview"><kbd>Overview</kbd></a>
  <a href="#whats-improved-in-v30"><kbd>New in v3.0</kbd></a>
  <a href="#features"><kbd>Features</kbd></a>
  <a href="#getting-started"><kbd>Getting Started</kbd></a>
  <a href="#usage"><kbd>Usage</kbd></a>
  <a href="#settings-overview"><kbd>Settings</kbd></a>
  <a href="#data--privacy"><kbd>Data & Privacy</kbd></a>
  <a href="#project-structure"><kbd>Project Structure</kbd></a>
  <a href="#interactive-code-tour"><kbd>Code Tour</kbd></a>
  <a href="#technology"><kbd>Technology</kbd></a>
  <a href="#faq"><kbd>FAQ</kbd></a>
  <a href="#support--supporters"><kbd>Support</kbd></a>
  <a href="#contributing"><kbd>Contributing</kbd></a>
  <a href="#credits--acknowledgments"><kbd>Credits</kbd></a>
  <a href="#license"><kbd>License</kbd></a>
</p>

---

## Overview

**AudioAuditor** is an audio analysis app for Windows, with a desktop beta for Linux, that checks for **suspected lossy-to-lossless transcodes**, **clipping**, **MQA encoding**, and **supported AI provenance and watermark signals**, estimates **frequency cutoffs**, and displays audio measurements and metadata. It includes a themeable interface, audio player, equalizer, spatial audio, spectrogram viewer, and real-time visualizer.

Whether you're an audiophile verifying your FLAC collection, a music producer checking masters, or just curious about the true quality of your library, AudioAuditor gives you the data you need at a glance.

---

## What's improved in v3.0?

v3.0 makes large libraries easier to work with, brings COSMIC into the AI checks, and adds more ways to inspect and play your audio. Results are easier to review, and everyday tasks do less repeated work.

- **Linux desktop beta:** the desktop app is available for Linux x64 and ARM64 as an AppImage, a .deb package or a .tar.xz archive, with the same analysis engine and settings as Windows. A macOS desktop build is not released yet.
- **Smoother everyday use:** start supported tracks sooner, switch songs with less repeated work, and spend less time opening Settings or preparing large imports.
- **COSMIC AI detection:** add an optional check for AI-generated music using a personal COSMIC API key, with upload approval and account-based allowance or billing.
- **More audio formats:** scan, play and convert TrueHD/MLP, inspect Dolby Digital Plus and Atmos information, identify AAC profiles such as xHE-AAC, IAMF, MPEG-H and OptimFROG files, and choose tracks and presentations. Some formats need the optional tools.
- **Clearer audio checks:** compare tagged BPM with an independent estimate, check for file damage, spot padded 24-bit and upsampled hi-res files, detect HDCD, and see the evidence and limits behind quality and AI results.
- **Easier library tools:** reopen saved reports, export without blocking the window, and use expanded CLI commands with resumable scans. Setup guides and folder summaries make the new options easier to find.
- **Faster, clearer scans:** every check is labelled quick, moderate, slow or very slow, long scans offer to skip the slower checks for that scan only, and the spectrogram and visualizer are no longer drawn while Now Playing or a minimized window hides them.
- **A better spectrogram:** a redesigned large viewer with fitted axes and a level readout, a Look menu and Expand button on the small view, dBFS levels, more color maps and windows, and a cutoff line that shows the evidence behind a verdict.

**v3.0.1** is a follow-up with many fixes. Playback can no longer jump far above the volume you chose, DR values follow the common DR meter, each CUE track gets its own results, and Audio Baseline shows when the sound in a file has changed. See the [changelog](CHANGELOG.md) for the full list.

The [release highlights and three measured performance improvements](CHANGELOG.md#measured-performance-improvements) include measurement conditions and workload limits. Expand the changelog sections for the detailed changes.

---

## Features

This is the short tour. The [full feature reference](FEATURES.md) lists every option, and the in-app **Guide** explains what each result means and where it can mislead you.

### Checks and measurements

Quality and format checks run on every scan. Everything else is optional, so you pay only for what you switch on.

- **Quality verdict** — A frequency-cutoff analysis flags files whose spectrum looks like a lossy source saved as lossless (FAKE), with REAL, UNKNOWN, OPTIMIZED and CORRUPTED as the other outcomes. It is evidence, not proof: band-limited masters can look suspicious too. An optional deep transcode check (MDCT frame alignment) looks for traces a cutoff cannot see, and never marks a file FAKE by itself.
- **Measurements** — Clipping (including peaks scaled down afterwards), true peak, integrated loudness (LUFS), dynamic range, silence and gaps, reported versus detected BPM, Replay Gain, fake stereo, bit depth and hi-res evidence, MQA, HDCD and "8D" mixes.
- **Strict hi-res verdict** — **Flag likely hi-res upsampling as FAKE** treats a steep 44.1/48 kHz source-limit wall in a higher-rate lossless file as FAKE. It is on by default; turn it off to keep this evidence separate in Resolution. Change it in Settings → Analysis, first-run setup, or the V3 upgrade guide, then reanalyze affected files.
- **Integrity and defects** — Optional deep integrity verification reads files end to end. The audio defect scanner looks for clicks, dropouts, stuck samples and abrupt cuts and lets you review them on a waveform.
- **AI evidence (beta)** — Content Credentials, decoded watermarks from an optional local detector pack, metadata markers, experimental acoustic checks, and opt-in online providers, each reported separately instead of as one percentage.
- **Identification and logs** — AcoustID fingerprinting, and scoring of EAC, XLD and whipper rip logs through the optional cambia tool.

### How long a scan takes

Scan speed depends mostly on which checks are on, then on how many files you add. Each optional check adds work for every track, so a big library multiplies it. These labels come from timing each check on its own over a mix of lossless files on one computer; they show the order of cost, not a promise of seconds.

| Cost | Checks |
|---|---|
| **Quick** | Clipping, fake stereo, MQA, bit depth and hi-res, HDCD, silence, dynamic range, 8D, experimental spectral AI |
| **Moderate** | Integrated loudness (LUFS), true peak |
| **Slow** | BPM, deep transcode check (MDCT) |
| **Very slow** | Deep integrity verification, audio defects |
| **Varies** | Local AI models (depends on what is installed and the scan mode), online checks (upload time) |

The setup screen and **Settings → Analysis → Scan speed** show the same labels. When you add files that would take about five minutes or more, AudioAuditor shows an estimate and offers to skip the slower checks **for that scan only**; your saved settings never change, and **Refresh** runs the skipped checks later. Files already in the scan cache don't count toward the estimate. The prompt can be turned off and back on in Settings. Scans of unchanged files are served from the cache, and Settings → Performance controls how many files are analyzed at once.

### Spectrogram

The spectrogram is shown in two places that share their settings.

**The small spectrogram under the library** follows your selection.

- **Look** menu for the color map and analysis window, plus **Log/Linear**, **Mono/L-R** (the difference between channels) and **Full/End** (the last 10 seconds, for fade-outs) buttons.
- **Expand** (or a double-click on the picture) opens the large viewer with the same channel, scale and end view.
- Mouse-wheel zoom up to 20 times with a scrollbar for panning; the part you can see is redrawn sharply shortly after you stop scrolling. Hover the frequency labels to see how the picture was rendered.
- **Visualizer** swaps it for the live audio visualizer; the visualizer draws only while it is the view on screen, and the small spectrogram is not generated while Now Playing or a minimized window hides it.
- Save as a labelled PNG from the right-click menu or with Ctrl+Shift+S. Saving several files at once numbers repeated names instead of overwriting.

**The large spectrogram viewer** (right-click a file → **Spectrogram → View Spectrogram**, Ctrl+Shift+V, or Expand) is a resizable window built for inspection.

- Opens fitted to the window with Hz, time and level axes that stay in view while you zoom and pan. **Fit** shows the whole recording, **100%** shows one picture pixel per screen pixel, Ctrl+wheel zooms and the wheel pans. Hover for the exact time, frequency and level.
- Choose Mono, Left, Right or L-R, Log or Linear, the whole recording or its end, and switch **HiFi** (a 16384-point FFT) for sharper frequency detail. Long renders show a percentage.
- Set the level floor and ceiling with the sliders; **Auto** fits them to the recording's loudest level and **Reset** returns to −130 to 0 dBFS. Pick one of five color maps (classic, Magma, Inferno, Viridis, grayscale) and one of three analysis windows (Kaiser, Blackman-Harris, Hann).
- Lines at 16, 19 and 20 kHz, and a labelled **cutoff line** at the frequency the scan measured for that file: "Detected cutoff" when the spectrum falls off a wall, "Highest content" when it doesn't.
- Tracks from a CUE sheet show only their own span, with the time axis starting at 0:00. A status line gives the image size, channel, scale and zoom.
- **Compare Spectrograms** (select two files) opens a side-by-side view: stacked, a dB-difference map (black where the files match, red where A is louder, blue where B is louder) and a draggable wipe, with offset and merge controls. It states the shared time and frequency range both files were trimmed to.

**Under the hood.** Levels are in dBFS, so a full-scale sine reads 0 dBFS at any FFT size and recordings compare directly. The default is a 4096-point FFT with a Kaiser window, which keeps the area above a lossy cutoff clean; overlapping windows catch short events. Up to 30 spectrograms are cached, and exported images follow the viewer's settings with a time axis and round frequency labels.

**From the command line**, `audioauditorcli spectrogram` renders a whole folder, a random sample, scanned or unscanned files, files with a given status, or the files in a saved report, with the same look, layout and naming options (see [Usage](#usage)).

### Player, Now Playing and visualizer

- **Built-in player** with queue, shuffle, loop modes, crossfade (seven curves), gapless playback, hi-res output, a 10-band parametric equalizer, headphone spatial audio, lyrics (synced, translated, karaoke), favorites and a floating Mini Player.
- **Now Playing** is a full-panel view with synced lyrics, album-color theming, background effects (Color Drift, Stars, Rain, Snow, Leaves, Underwater) and customizable layouts and layout profiles.
- **Visualizer** — a 64-band display in six styles (Bars, Mirror, Particles, Circles, Scope, VU Meter) with auto-cycle and its own color theme. It stops when it isn't the visible view — when you switch to the spectrogram, while Now Playing or the Mini Player owns the display, while the window is minimized or hidden, and while playback is paused — and redraws at about half the rate during a scan. **Reduce Motion** and **Battery Saver** stop animations entirely.

### Library tools

- **Batch Editor** — manual edits, auto-tagging from MusicBrainz and other providers, pattern-based renaming, format conversion (including HDCD decoding) and tag clean-up, each with a preview before anything is written.
- **Metadata tools** — paste metadata, transfer tags between folders, write analysis results into tags, strip tags.
- **Organizing** — duplicate detection, an audio baseline that shows when the sound in a file has changed, playlist and CUE import, waveform comparison, sheet-music lookup, six configurable music-service search buttons.
- **Export** — Excel, CSV, text, PDF and Word reports that can be reopened later, with exports running in the background.

### Appearance, integrations and housekeeping

- Ten themes plus custom themes and fonts, with album-art ColorMatch and a Settings search box.
- Discord Rich Presence, Windows media controls, and scrobbling to Last.fm, Libre.fm, ListenBrainz and Maloja.
- A built-in, searchable, offline **Guide**; local-only **Wrapped** listening statistics; session restore and crash recovery; optional verified updates and safety notices; a CLI with resumable scans.

### Supported Formats

51 audio file extensions are accepted; the table groups them by format family. Decoding depends on the stream variant and available tools.

| Lossless | Lossy | Containers & Other |
|----------|-------|--------------------|
| FLAC / FLA | MP3 | DSF (DSD) |
| WAV / BWF / RF64 | MP2 | DFF (DSD) |
| AIFF / AIF | AAC | AU / SND |
| APE | OGG | MKA / MKV (Matroska) |
| WV (WavPack) | OPUS | WEBM |
| ALAC | WMA | 3GP / 3G2 |
| TTA | AMR | M4A / M4B / M4R |
| TAK | AC3 | MP4 |
| TrueHD (THD / TRUEHD) | EAC3 / EC3 (Dolby Digital Plus) | M2TS / MTS / TS |
| MLP | Musepack (MPC / MP+) | IAMF / Eclipsa Audio (IAMF) |
| OptimFROG (OFR) | Speex (SPX) | MPEG-H 3D Audio (MHAS) |
| | OptimFROG DualStream (OFS) | |

> **Raw streams and containers:** Raw `.thd`, `.truehd` and `.mlp` streams use the built-in managed decoder without FFmpeg. Supported TrueHD/MLP tracks in `.mka`, `.mkv`, `.mp4`, `.m4a`, `.m2ts`, `.mts` and `.ts` containers need the optional extended-format tools for extraction, then use the same managed decoder. Dolby Digital Plus Atmos checks require the verified tools. Atmos information describes detected signaling, not immersive Atmos rendering.

> **Immersive and newer codecs:** AAC files show their profile in the Format column when it is not plain AAC-LC, so xHE-AAC, HE-AAC and HE-AAC v2 are named instead of passing for ordinary AAC. Windows 11 (22H2 or newer) decodes every xHE-AAC feature; FFmpeg's xHE-AAC support is partial, and a file it can only partly decode is reported as such with no quality verdict. IAMF (the format behind Eclipsa Audio) is identified with its channel or ambisonics layout and plays and is analyzed from its base layer through FFmpeg, without immersive rendering. MPEG-H 3D Audio (the format behind Sony 360 Reality Audio) is identified with its reference layout but cannot be decoded; raw `.iamf` files play but cannot be seeked. OptimFROG files are identified from their header; playing and analyzing them uses your own installed copy of OptimFROG, which AudioAuditor never ships.

> **Container note:** MKA and WEBM are Matroska containers, so the extension does not say what is inside them. AudioAuditor reads the codec ID out of the container and analyzes the file as that codec — FLAC inside an MKA is treated as lossless, Opus is measured against the Opus curve, and the Format column shows the codec it found (`.mka (FLAC)`). Files whose inner codec is not one of the formats above are still read for metadata.

> **Decoder requirements:** **TrueHD/MLP, FLAC, WAV, AIFF, OGG/Vorbis, Opus, MP3/MP2 and DSD** have managed decoding paths. Support still depends on the stream variant, codec, and available decoder; recognizing an extension does not guarantee that every file can be decoded. Other formats may require **ffmpeg**, which AudioAuditor runs as a separate process. Install it for fallback decoding on Linux and macOS:
>
> ```
> sudo apt install ffmpeg      # Debian/Ubuntu
> brew install ffmpeg          # macOS
> ```
>
> On **Windows**, grab a build from **<https://ffmpeg.org/download.html>** (pick one whose name contains `lgpl`) and either put it on your `PATH` or drop `ffmpeg.exe` into a `third-party\ffmpeg\` folder next to `AudioAuditor.exe`. Settings > Extended Formats and the Batch Editor offer **Enable extended formats** for automatic verified setup, plus manual executable selection.
>
> Run `audioauditorcli --version` to check whether ffmpeg was found. Without a usable decoder, AudioAuditor can read supported metadata but cannot perform waveform quality analysis. Windows codec availability varies too; install ffmpeg for formats without a working decoder, including APE, WavPack, TTA, TAK, Musepack, and Speex.

### Built-in Guide

Open **Guide** in the toolbar (or its **More** menu), or **Settings → About → Open guide** for searchable, offline explanations of verdicts, analysis checks, measurements, and scan settings. Help buttons beside analysis controls open the relevant topic. **Quality Details → Understand this verdict** explains a track's status alongside its recorded evidence.

**FAKE** means a suspected transcode or upconversion, not AI-generated audio. For example, saving MP3 audio as FLAC does not restore lost detail. Quality verdicts, integrity verification, and AI evidence answer separate questions; the guide explains their limits and how to investigate a result.

---

## Getting Started

### Prerequisites

**To run AudioAuditor:**
- **Windows 10** or later (x64)
- **Linux desktop beta:** x64 or ARM64 with glibc 2.35 or newer, such as Ubuntu 22.04 or Debian 12. Use the AppImage, the .deb package or the .tar.xz archive from the release page
- **No runtime required** — the published executable is fully self-contained with the .NET 10 runtime embedded

**To build from source:**
- **.NET 10 SDK** or newer — check with `dotnet --version`
- Visual Studio with .NET 10 support is optional; the `dotnet` CLI is enough
- The Windows GUI must be built on Windows. The CLI builds on Windows, Linux, and macOS

### Uninstall on Windows

Close AudioAuditor and any running CLI commands. Open **Settings → Apps → Installed apps** (**Apps & features** on Windows 10), select **AudioAuditor** or **AudioAuditor CLI**, and choose **Uninstall**. The two programs have separate entries. For a portable copy, delete the executable when it is closed.

Starting with the 3.0.1 installers, **Keep my AudioAuditor data for future use** is checked by default. Leave it checked if you plan to reinstall or still use another copy. Earlier installers keep the data without asking.

To reset the default profile, clear the checkbox and confirm removal for the Windows account shown. This removes settings, saved sign-ins, favorites, history, statistics and scan caches shared by the desktop app, CLI and portable copies. Music, saved reports, backups, logs, downloaded tools, custom data locations and other Windows accounts are left alone. Silent uninstalls keep the profile.

### Welcome Dialog
First launch offers skippable setup: an introduction, **Understanding results**, scan choices, privacy preferences, and getting started. Verdict explanations appear before the scan choices, and the results guide can be opened without losing setup choices. Optional online providers require separate setup and consent. Checks can be changed later in **Settings → Analysis**. Replay setup or the interface tour from **Settings → About**; returning users keep their preferences and can open the guide at any time.

### CLI

AudioAuditor CLI uses the same Core analysis engine as the Windows GUI. It starts from the analysis settings saved in the desktop app (flags, profiles and the CLI config still take precedence, and `--defaults` ignores them), so results match when decoders and optional components match; available codecs can differ. It also covers exports, metadata viewing/editing/enrichment, spectrograms, batch renaming, duplicate finding, AcoustID identification, and CD rip-log scoring. Self-contained builds do not need a separate .NET runtime. Use the binary for your operating system and keep required sidecars alongside it; ffmpeg, cambia, and the local AI detector pack are optional separate components.

**Interactive Mode** — Launch with no arguments (or double-click the exe) to enter a persistent REPL session with colored prompts, `cd`/`ls`/`clear` navigation, and drag-and-drop path support:

```
audioauditor> scan "D:\Music\album"
audioauditor> info song.flac
audioauditor> export "D:\Music" -o results.csv
```

**CLI Commands:**

Run `AudioAuditorCLI user-guide` to browse the same guide available in the GUI, or choose **User Guide** from the interactive menu. Use `user-guide fake` to read a topic, `user-guide --list` for topic IDs, and `user-guide --search "bpm tempo"` to find topics. `user-guide --all` prints the complete guide; `AudioAuditorCLI user-guide --all > guide.txt` saves it for offline reading. Running `user-guide` with redirected input or output also prints the complete guide. Interface directions and shortcuts in the guide describe the GUI; use `<command> --help` for CLI instructions.

Run `AudioAuditorCLI credits` for component credits and license names. Use `credits --list-notices` to list bundled license files, then `credits --license TrueHD-LICENSE.txt` to read one in full. License text is included in the executable. Source copies are in `Third.Party.Notices/`.

| Command | Alias | Description |
|---------|-------|-------------|
| `scan <path>` | `analyze` | Scan files or folders for quality |
| `info <file>` | — | Detailed analysis of a single file |
| `export <path> -o <file>` | — | Analyze and export results |
| `metadata <action> <file>` | `meta`, `tags` (interactive mode only) | View, edit, strip, or auto-enrich metadata |
| `spectrogram <path>` | `spectro` | Generate spectrogram PNG(s) |
| `rename <path>` | — | Batch-rename files from their tags (preview-first, `--dry-run`) |
| `duplicates <path>` | `dupes`, `dupe` | Find duplicate tracks in a folder |
| `baseline <save\|check\|accept\|forget> <path>` | | Remember the audio in your files and check later whether it changed |
| `identify <file>` | `id` | Identify a track via AcoustID fingerprint |
| `checklog <path>` | `riplog` | Score an EAC / XLD / whipper CD rip log |
| `ai-capabilities` | `ai-caps`, `capabilities` | Show installed AI detectors and configured remote checks |
| `credits` | — | Show open-source credits and licenses |
| `user-guide [topic-id]` | — | Browse or read the GUI guide; supports `--list`, `--search`, and `--all` |
| `selfcheck` | — | Run built-in assertions for core application behavior |
| `mdct-scan <path>` | — | Report the deep transcode check's raw ratio across a folder, to check the threshold against your own library |
| `keys [list \| set \| reset]` | — | View and change the keys used in interactive mode (see [Keys and the prompt](#keys-and-the-prompt)) |

From a shell, version and help are flags rather than commands: `--version` / `-V` and `--help` / `-h`.

**Interactive-mode commands:** these work only inside the interactive shell (run `audioauditorcli` with no arguments), not as arguments from your own terminal.

| Command | Alias | Description |
|---------|-------|-------------|
| `browse [filter]` | `results --browse` | Full-screen browser for the last scan or report: move through files, filter, sort, show only flagged files, open details, and open, reveal or copy a file |
| `config` | — | Guided config file editor (show / edit / reset / path) |
| `cd [dir]` | — | Change working directory; prints current if no arg |
| `ls` / `dir` | — | List files with color coding (green = audio, yellow = archive, cyan = dirs) |
| `clear` / `cls` | — | Clear terminal screen |
| `version` | — | Show version, runtime, and OS info |
| `help` / `?` | — | Show available commands |
| `exit` / `quit` / `q` | — | Exit interactive mode |

> **Tip:** In interactive mode, you can type or paste any valid file/folder path directly and it will automatically run `scan` on it.

#### Keys and the prompt

The interactive prompt colours what you type: known commands and flags are highlighted, an unknown command or flag is marked, and a path that does not exist is underlined once you move past it. As you type, the most recent matching command from your history appears in grey; press → or End to accept it.

| Key | What it does |
|-----|--------------|
| Tab | Complete a command, flag or path. Press it twice on a flag to list the command's flags with a short description of each |
| ↑ / ↓ | Step through earlier commands |
| Ctrl+R | Search your command history as you type; press Ctrl+R again for older matches, Enter to run, Esc to cancel |
| Ctrl+← / Ctrl+→ | Move one word at a time (words stop at spaces and at the folders of a path) |
| Ctrl+W, Ctrl+Backspace | Delete the word before the cursor |
| Ctrl+Delete, Alt+D | Delete the word after the cursor |
| Ctrl+U / Ctrl+K | Delete to the start / end of the line |

While a scan runs in a terminal, a status block stays at the bottom of the window. It shows a progress bar, how many files per second are being checked, the verdicts so far, and the files being analysed right now with how long each has taken, so a file that is taking unusually long stands out. Flagged and failed files are printed above it as soon as they finish. Press `p` to pause or resume and `s` to stop.

Every one of these keys, and the keys in the search bar, the results browser and watch mode, can be changed. Run `keys` to open the key editor: pick an action, press Enter, then press the key you want. `a` adds a second key, `d` removes one, `r` resets the action and `R` resets everything. From a script, use `keys list` (add `--json` for machine-readable output), `keys set <action> <key>[, <key>]` and `keys reset [<action>]`. Changes are saved to `cli-keys.txt` next to your other CLI settings. Enter, Esc and Ctrl+C always keep their meaning, so a screen can always be left.

**Global Flags:**

```
--no-color          Disable colored output (also respects NO_COLOR env variable)
--no-fun            Disable scanning word animations, tips, and completion messages
--eta               Show estimated time remaining during scan (default: off)
--no-update-check   Skip the background update check on startup
--version, -V       Show version, runtime, and OS information
--help, -h          Show usage help
```

Update and advisory checks run in the background while a command works, so they never hold up its output. The CLI checks for a new release at most once a day and refreshes safety advisories at most every few hours; on a run where a check is due it waits up to two seconds after the command finishes, and on other runs it does not touch the network at all. Any notice is printed after the command's own output, on standard error.

**Analysis Flags (`scan` / `analyze`):**

Clipping, MQA, fake-stereo, and bit-depth/hi-res resolution checks are enabled by default. HDCD detection is **off by default**; use `--hdcd` to enable it (needs FFmpeg). Local AI checks are **off by default**; use `--ai` to enable them, with the optional pack required for neural checks. Silence, dynamic range, true peak, LUFS, and BPM are **off by default** and can be enabled individually or together with `--thorough`. AI detection mode and full-file measurements are separate settings; `--fast` selects Fast AI mode and `--thorough` enables local AI in Thorough mode alongside full-file measurements.

```
--verbose, -v       Detailed per-file output
--json              Machine-readable JSON output (20+ fields per file)
--strict            Exit 2 if discovery or analysis is incomplete (default: exit 0)

  Enable the opt-in detectors (all off unless requested):
--thorough          Enable those measurements and select Thorough AI mode
--silence           Enable silence detection
--dynamic-range     Enable dynamic range measurement
--true-peak         Enable true peak measurement
--lufs              Enable integrated LUFS measurement
--bpm               Enable BPM detection
--hdcd              Detect HDCD in 16-bit CD-format files (needs FFmpeg)
--8d                Detect 8D mixes (a stereo image circling the listener)
--experimental-ai   Enable spectral AI detection
--ai                Enable local AI provenance and installed watermark checks
--cosmic            Also check each file with COSMIC (uploads it; needs a COSMIC
                    API key in COSMIC_API_KEY or saved in the app)

  Force the opt-in detectors back off (undoes --thorough or a cli-config.txt default):
--fast              Disable those measurements, HDCD and the resolution check,
                    and skip the neural AI pack
--no-silence        Disable silence detection
--no-dynamic-range  Disable dynamic range measurement
--no-true-peak      Disable true peak measurement
--no-lufs           Disable LUFS measurement
--no-bpm            Disable BPM detection
--no-hdcd           Disable HDCD detection
--no-8d             Disable 8D detection

  Disable the on-by-default detectors:
--no-clipping       Disable clipping detection
--no-mqa            Disable MQA detection
--no-resolution     Skip the bit-depth and hi-res evidence check
--no-fake-stereo    Disable fake stereo detection
--no-ai             Disable AI watermark/metadata detection

  Other:
--rip-log           Score the EAC / XLD / whipper log next to the files and show a
                    Rip Log column (one cambia run per folder; opt-in, same as the GUI)
--always-full       Always run the full-file pass instead of sampling
--cutoff-allow <hz> Enable the frequency-cutoff allowance at this many Hz
--no-cutoff-allow   Disable the frequency-cutoff allowance
--flag-hi-res-upsample
                    Flag likely 44.1/48 kHz upsampling as FAKE (default)
--no-flag-hi-res-upsample
                    Keep likely hi-res upsampling separate from FAKE
--no-tips           Suppress tip messages during analysis
--status <filter>   Show only: real, fake, unknown, corrupt, optimized
--filter <query>    Show only matching files, using the interactive search terms:
                    words, status:fake, ext:mp3, folder:live, is:clip, or a flag
                    (ai, clip, stereo, silence, error, mqa, hdcd, cue, flagged).
                    Numbers: bitrate, rate, bits, duration, cutoff, lufs and dr,
                    as in bitrate>=256. A leading - leaves matches out: -ext:mp3
--sort <key>        Order files in each folder: name, cutoff, bitrate, status
--display <mode>    adaptive, classic, compact or detailed
--wrap <mode>       smart, middle or none
--no-truncate       Same as --wrap none
--columns <list>    Listing columns: format, bitrate, cutoff, lufs, tp, dr, bpm, rg,
                    defects, integrity, riplog, flags. Without it, every measurement
                    you enabled (LUFS, DR, BPM, ...) gets its own column
--fail-on <list>    Exit 3 when any scanned file matches, e.g. fake,corrupt or clip,ai
--threads <n>       Max parallel analysis workers (default: half logical cores)
--cpu <mode>        Workers: auto=half cores, low=2, medium=4, high=8, max=16
--memory <mb>       Soft working-set target in MB; auto disables the target
                    Presets: low=512, medium=1024, high=2048,
                    very-high=4096, max=8192
--recursive, -r     Recurse into subdirectories (default for folders)
--no-recursive      Do not recurse into subdirectories
--no-config         Skip loading the config file for this run
--defaults          Ignore the analysis settings saved in the desktop app
```

**Export Flags (`export`):**

```
-o, --output <file> Output file path (required)
--format <fmt>      Force export format: csv, txt, pdf, xlsx, docx
--status <s>        Filter results: real, fake, unknown, corrupt, optimized
--filter, --sort, --fail-on  Same as analyze
--columns <list>    Main report columns, in order, by header ("File Name", "LUFS") or
                    short name (name, path, bitrate, cutoff, tp, dr, rg, defects,
                    riplog, ai). Other results still follow as detail fields
--rip-log           Fill the Rip Log Score column from the folder's rip log
--strict            Exit 2 if discovery or analysis is incomplete (default: exit 0)
--threads, --cpu, --memory, --recursive, --no-recursive  Same as analyze
```

Every analysis flag above also works with `export`, except `--cosmic`.

With `--strict`, `analyze` and `export` return exit code `2` when inputs are skipped or fail analysis. Completed results remain available, and quality verdicts alone do not cause failure. To fail on a verdict, use `--fail-on`, for example `--fail-on fake,corrupt`. It returns exit code `3` when any scanned file matches, even if `--status` or `--filter` hides that file from the listing. Invocation or output failures return `1`; cancellation returns `130`.

**Metadata Flags (`metadata set`):**

```
--title <text>          Set track title
--artist <text>         Set artist
--album <text>          Set album
--album-artist <text>   Set album artist
--year <n>              Set release year
--track <n>             Set track number
--track-count <n>       Set total tracks
--disc <n>              Set disc number
--disc-count <n>        Set total discs
--genre <text>          Set genre
--bpm <n>               Set BPM
--composer <text>       Set composer
--conductor <text>      Set conductor
--grouping <text>       Set grouping
--copyright <text>      Set copyright
--comment <text>        Set comment
--lyrics <text>         Set lyrics
--cover <image-path>    Set album cover from image file (PNG/JPEG/BMP/GIF)
--dry-run               Preview changes without writing (single file or batch)
```

> **Batch metadata editing:** `metadata set <folder>` applies the specified tags to all audio files inside the folder. Respects `--recursive` / `--no-recursive`.

**Metadata Enrichment Flags (`metadata enrich <file-or-folder>`):**

Auto-fills missing tags from online sources, printing a per-file ✓/~/✗ line as each one finishes and listing anything unmatched at the end. MusicBrainz, iTunes, and Cover Art Archive are always on; the rest are opt-in. Soundtrack/OST context is detected automatically (composer filled, album artist set to "Various Artists" for compilations).

```
--all                    Overwrite existing tags too (default: fill missing only)
--acoustid               Also match by AcoustID fingerprint (needs a key)
--api-key <key>          AcoustID API key           (env: ACOUSTID_API_KEY)
--dry-run                Preview proposed changes without writing
-y, --yes                Apply without the confirmation prompt
--no-recursive           Do not recurse into subfolders

  Extra sources:
--deezer                 Also search Deezer       (no key needed)
--theaudiodb             Also search TheAudioDB   (no key needed)
--discogs-token <t>      Enable Discogs           (env: DISCOGS_TOKEN)
--fanarttv-key <k>       Enable fanart.tv         (env: FANARTTV_API_KEY)

  Streaming link → Comment field (opt-in; appended, never clobbers an existing comment):
--streaming-link <p>     Platform: deezer, apple, spotify, youtube
--spotify-id <id>        Spotify Client ID        (env: SPOTIFY_CLIENT_ID)
--spotify-secret <s>     Spotify Client Secret    (env: SPOTIFY_CLIENT_SECRET)
--youtube-key <k>        YouTube Data API key     (env: YOUTUBE_API_KEY)
```

**Spectrogram Flags (`spectrogram`):**

```
# Choose files
--from-report <file>     Use the files listed in a saved scan report
--scanned / --unscanned  Only files with, or without, saved scan results
--status <s>             Only this result: real, fake, unknown, corrupt, optimized (scans files that need it)
--limit <n>              Stop after n files
--random                 Pick at random instead of in path order
--seed <n>               Repeat the same random pick
--cue-tracks             Render each CUE track instead of the whole album image (naming a .cue file does this for you)
--dry-run                List what would be saved without rendering

# Choose where images go
-o, --output <dir>       Output folder (default: current folder)
--layout <mode>          flat (default), mirror (copy the input folder structure) or beside (next to each audio file)
--name <template>        File name with optional subfolders, using {name} {folder} {artist} {album} {title} {track} {status}
--overwrite              Replace existing images instead of adding _1, _2 and so on

# Choose the look
--width <px>             Plot width, 200–8000 (default: 1200)
--height <px>            Plot height, 100–4000 (default: 400)
--raw                    Only the plot: no title, axes, legend or lines
--linear                 Use linear frequency scale instead of logarithmic
--channel <c>            mono (default), left, right or difference
--difference             Same as --channel difference
--end / --end-seconds <n>  Only the last 10 seconds, or the last n seconds
--hifi                   16384-point FFT: sharper frequency detail, slower
--window <w>             kaiser (default), blackman-harris or hann
--colormap <c>           classic (default), magma, inferno, viridis or grayscale
--floor / --ceiling <dB> Levels shown as the darkest and brightest colors (default: -130 and 0)
--cutoff                 Scan files without saved results so the cutoff line always appears
```

Images have a title, axes, a dB legend and lossy cutoff lines unless you pass `--raw`, so they are 154 pixels wider and 52 pixels taller than the plot. `--threads`, `--cpu`, `--memory`, `--recursive` and `--no-recursive` work as they do for scans. The command exits with 0 when it finishes, 1 when nothing could be saved, 2 under `--strict` when any file failed, and 130 when cancelled. On a Linux system with no fonts installed, images have axes without text and a warning explains why.

**Stdin Pipe Support** — Pipe paths directly into the CLI: `echo "D:\Music" | audioauditorcli analyze`. Both `analyze` and `export` accept piped input. More than 50,000 nonblank paths produces an error instead of silently truncating the input.

**Config File** — Place default flags in `%APPDATA%\AudioAuditor\cli-config.txt` (one flag per line) and they'll be applied automatically on every run. Run `config` in interactive mode for a guided setup wizard.

**Interactive Scan Controls** — During a scan, press keys without Enter:
- `p` — Toggle pause/resume
- `r` — Resume explicitly
- `q` or `s` — Stop/cancel early

Pause states are shown in the progress bar: `[PAUSED]`, `[FINISHING IN-FLIGHT...]` (while draining workers), or `[STOPPING...]`. Progress uses ANSI cursor positioning to redraw in-place; falls back to `\r` overwrite on legacy terminals.

**Archive Auto-Extraction** — Dropping or passing archives (`.zip`, `.rar`, `.7z`, `.tar`, `.tgz`) extracts supported audio to a temp folder for scanning. Path traversal checks and limits apply: 10,000 entries, 2 GiB per extracted file, and 4 GiB total extracted size. Cleanup is attempted after use; an interrupted process can leave temporary files.

**Scan Cache** — Results in `scan_cache.db` (an SQLite database) are reused when the file size, modification time, analysis settings, and relevant decoder/detector identities match. Changed settings or components can require a fresh analysis. A cache from an earlier version is imported automatically on first launch.

Scan caching is on by default and is enabled once when upgrading. Turn it off in **Settings → Cache & Files → Remember previous scan results** if preferred; that choice is kept on later launches. Caching speeds up repeat scans of unchanged files. The first scan still analyzes the audio.

---

### CLI audio and automation

```text
audioauditorcli analyze "D:\Music" --jsonl --checkpoint scan.jsonl
audioauditorcli analyze --resume scan.jsonl --jsonl
audioauditorcli convert "D:\Music\album" --format flac --output "D:\Converted" --dry-run
audioauditorcli convert "D:\Music\album" --format flac --output "D:\Converted" --yes
audioauditorcli replaygain "D:\Music\album" --dry-run
audioauditorcli replaygain "D:\Music\album" --yes
audioauditorcli replaygain "D:\Music\album" --album-gain --yes
```

`--jsonl` emits one `{"type":"result","result":{...}}` line per completed recording, followed by a `summary` containing `total`, `processed`, `emitted`, `reused`, `failed`, `incomplete`, `cancelled`, and `exitCode`. Results include requested optional checks before publication. Parallel scans use completion order. Diagnostics use stderr. Existing `--json` retains its array format; the two output modes are mutually exclusive.

A checkpoint is created only at a new path. Resume emits the full report, reusing successful results whose source path, size, modification time, and analysis fingerprint still match. Changed, failed, and unfinished recordings run again. Resume restores the saved inputs and analysis settings and ignores saved CLI config defaults; output filters and concurrency can be changed. It recovers an incomplete final journal append, but rejects corrupt complete records. Archive contents are re-extracted and analyzed again. Journals contain paths, settings, and results, never API keys. Resuming a COSMIC scan requires upload confirmation or an explicit `--cosmic` to authorize new requests.

`convert` supports MP3, FLAC, WAV, AAC/M4A, Ogg Vorbis, Opus, WMA, and AIFF through FFmpeg. Originals are kept by default. Use `--delete-original` to delete eligible originals after their converted outputs are saved. The original is also kept when the new file would be missing tags or artwork, and the message lists what is missing. If the original is kept or can't be deleted, the command keeps the output, reports `converted-original-kept`, and exits with code `2`. Existing destinations are skipped unless `--overwrite` is supplied; another input file can never be an output. Use `--quality` for MP3/Vorbis, `--bitrate` for AAC/Opus/WMA, and `--no-metadata` to omit tags and artwork. `--decode-hdcd` decodes HDCD-encoded sources; WAV, AIFF and FLAC output is then written as 24-bit.

`replaygain` writes track gain and sample-peak tags using gated BS.1770 loudness at a −18 LUFS target, shared with the Windows writer. It does not change audio samples. Add `--album-gain` to measure the tracks of each album together and store album gain too; a track without an album tag gets track gain only, and an album with an unreadable track gets no album gain. Opus files store the gain in `R128_TRACK_GAIN` and `R128_ALBUM_GAIN`. Mono, stereo, and standard WAVE-order 5.1 are supported. Silent, insufficiently loud, or sub-400-ms recordings without a measurable result are reported as failures. CLI writes create pre-write backups by default; `--no-backup` disables them. Files changed after measurement must be measured again.

Both audio tools show a preview and ask before writing. `--dry-run` writes nothing; `--yes` applies without a prompt and is required with redirected input. `--json` returns per-file outcomes, with previews on stderr. They accept files/folders, not archive contents or virtual CUE tracks. Completed work is kept on cancellation. Exit codes are `0` for success or intentional skips, `2` for incomplete work, `1` for invocation/output errors, and `130` for cancellation.

`baseline` remembers the audio stored in each file and ignores tags and artwork:

```bash
audioauditor baseline save "path/to/music"
audioauditor baseline check "path/to/music"
audioauditor baseline accept "path/to/music/song.flac"
```

`check` returns exit code `3` when audio changed, may be corrupt or is missing, and `2` when some files could not be checked. `save` only adds new files; a file that differs is reported until you `accept` it.

Quality results now include a reason, measurements, limitations, and suggested next steps in Windows **View Quality Details…**, CLI detail output, JSON, and all report formats. Passing a check does not prove provenance; source bitrate remains an estimate. Cached results without recorded explanations can be refreshed.

### More CLI workflows

```powershell
# Reopen saved results, including when source audio is offline
AudioAuditorCLI report saved.json --json
AudioAuditorCLI export --from-report saved.json -o report.xlsx

# Review changes before applying them
AudioAuditorCLI metadata batch "C:\Music\Album" --album "Album name" --track-start 1 --dry-run
AudioAuditorCLI metadata import "C:\Music\Album" --input tags.csv --fields Title,Artist --dry-run
AudioAuditorCLI metadata import "C:\Music\Album" --input tracklist.txt --match number --dry-run
AudioAuditorCLI metadata transfer "C:\Music\New rip" --source "C:\Music\Tagged rip" --fields Album,Genre,CoverArt --dry-run
AudioAuditorCLI metadata clean "C:\Music\Album" --dry-run
AudioAuditorCLI metadata write-analysis song.flac --fields LUFS,TRUE_PEAK --dry-run
AudioAuditorCLI metadata strip song.flac --fields Comment,Cover --dry-run
AudioAuditorCLI metadata save-cover song.flac -o cover.jpg

# File and library tools
AudioAuditorCLI files copy "C:\Music\Album" -o "D:\Music backup" --dry-run
AudioAuditorCLI files playlist "C:\Music\Album" -o album.m3u8 --yes
AudioAuditorCLI compare original.wav candidate.mp3 --json
AudioAuditorCLI compare original.wav candidate.wav --exact
AudioAuditorCLI duplicates "C:\Music" --json
AudioAuditorCLI compare original.wav candidate.wav --spectrogram -o comparison.png
AudioAuditorCLI spectrogram "C:\Music" --status fake --cutoff -o evidence
AudioAuditorCLI spectrogram "C:\Music" --random --limit 20 --seed 7 -o samples
AudioAuditorCLI spectrogram "C:\Music" --name "{status}/{artist}/{name}" -o sorted
AudioAuditorCLI spectrogram album.cue -o tracks
AudioAuditorCLI favorites list --json
AudioAuditorCLI stats --from 2026-01-01 --to 2026-12-31 --json
AudioAuditorCLI lookup song.flac --service Spotify
AudioAuditorCLI sheetmusic song.flac --json
```

Use each command's `--help` for options. New metadata and file workflows accept `--yes` to apply reviewed work and `--json` for structured output. Use `--backup` for metadata backups. Copy/move commands preserve existing destination files. Select every recording referenced by a CUE sheet to transfer the sheet with its relative subfolders. Preview with `--dry-run` to check for conflicts. A partial move that would break the sheet is blocked. `rename` also supports `--name-case`, `--spaces`, `--strip-featuring`, `--find`, `--replace`, and `--track-padding`.

`analyze` and `info` accept explicit `--openai` and `--resemble` verification flags. These upload audio using personal credentials from the environment or the encrypted credential store; they are never enabled by saved CLI defaults. OpenAI provenance checks are not eligible for zero retention. Resemble uploads full recordings for Detect plus Watermark, requests zero retention, and may bill both checks; cancellation may not stop processing or charges. Resume requires those flags again. The CLI honors the shared Offline Mode preference, and `--offline` suppresses network access for the current process.

<details>
<summary>Command-line coverage and compatibility</summary>

### Command-line and desktop coverage

The Windows desktop app and `AudioAuditorCLI` use the same Core analyzer, analysis settings snapshots, local detectors, cache fingerprint format, file discovery helpers, and report exporters. Use each command's `--help` for its supported options.

| Workflow | CLI support |
| --- | --- |
| Analyze files, folders, playlists, archives and CUE tracks | `analyze` / `scan` |
| Full measurements or faster scans | `--thorough` / `--fast`; individual measurement switches |
| Local provenance checks and detection capabilities | Analysis options and `ai-capabilities` |
| COSMIC verification | Explicit `--cosmic` option and upload consent |
| Export reports | `export`; shared CSV, text, PDF, XLSX and DOCX exporters |
| Inspect and edit tags, artwork and metadata | `info` and `metadata` |
| Spectrograms, renaming and duplicates | `spectrogram`, `rename`, `duplicates` |
| Check whether audio has changed | `baseline` |
| Fingerprint identification and rip-log checking | `identify`, `checklog` |
| MDCT alignment inspection | `mdct-scan` |
| Quality-verdict explanations | `info`, verbose analysis, JSON/JSONL, shared reports |
| Streaming and resumable analysis | `analyze --jsonl`, `--checkpoint`, `--resume` |
| Audio conversion | `convert`; previews, explicit overwrite, optional original deletion |
| Track and album ReplayGain writing | `replaygain`, `--album-gain`; same gated BS.1770 measurement as Windows |
| OpenAI and Resemble verification | `analyze` / `info` with explicit `--openai` / `--resemble` |
| Reopen saved reports without decoding audio | `report`; `export --from-report <file>` |
| Manual batch fields, track numbering and cover actions | `metadata batch` |
| Clean source/sponsor tags | `metadata clean` |
| Paste/import tracklists, tables and field blocks | `metadata import --input <text-file>`, `--match title\|number\|order` |
| Copy master metadata or match another folder | `metadata copy` / `metadata transfer` with `--source` and optional `--fields` |
| Write selected measurements to audio tags | `metadata write-analysis --fields <keys>` |
| Strip selected fields and save embedded covers | `metadata strip --fields <groups>`; `metadata save-cover -o <image>` |
| Case, space, featuring and find/replace rename transforms | `rename --name-case`, `--spaces`, `--strip-featuring`, `--find`, `--replace`, `--track-padding` |
| Copy/move audio and save playlists | `files copy`, `files move`, `files playlist` |
| Waveform and spectrogram comparisons | `compare`; `compare --spectrogram -o <png>` |
| Saved favorites and order | `favorites list`, `add`, `remove`, `up`, `down` |
| Wrapped statistics | `stats`, optionally with inclusive `--from` / `--to` dates |
| Music-service and sheet-music links | `lookup`; `sheetmusic` |
| TrueHD inspection and extended-format setup | `truehd`; `ffmpeg status`, `install`, `remove` |

`analyze --json` writes one JSON array to stdout. Diagnostics and update notices use stderr. Existing fields retain their names and types; `album`, `analysisSampleRate`, and `estimatedSourceBitrate` are additional fields. The input sample rate and analysis sample rate can differ.

Configuration defaults apply before explicit command options. Global switches, aliases, offline mode, credential storage, upload consent, cancellation, and strict exit behavior retain their existing meanings. `--strict` returns 2 for an incomplete scan. A quality verdict fails a scan only when `--fail-on` names it, in which case the scan returns 3.

The CLI honors the shared `OfflineModeEnabled` preference before starting network work; `--offline` also disables network access for the current process. CLI scans start from the analysis settings saved in the desktop app, except uploads to COSMIC, OpenAI and Resemble, which the CLI asks for per run; appearance and player preferences are not shared. Saved scan defaults do not apply to report-only exports.

Provider flags authorize uploads for that run and are never taken from saved CLI defaults. OpenAI reads `OPENAI_API_KEY` or the saved OpenAI credential and uploads the supported segments; its provenance checks are not eligible for zero retention. Resemble reads `RESEMBLE_API_KEY` or the saved credential and uploads the full recording directly for Detect plus Watermark, requesting zero retention. Both Resemble checks may be billed, and cancellation may not stop processing or charges. No provider upload is enabled by selecting an output field.

Checkpoints without the new providers retain schema 2. Checkpoints containing OpenAI or Resemble authorization use schema 3, which older CLI builds reject. Current builds also read schemas 1 and 2. Resume requires the provider flags again before any new uploads. Streaming totals count analyzed source files; emitted rows can also include virtual CUE tracks derived by the same service as Windows.

New source-changing metadata workflows preview first and require confirmation or `--yes`; `--dry-run` leaves files unchanged. `--backup` enables per-file backups. Existing `metadata set`, unqualified `metadata strip`, and `metadata remove-cover` retain their earlier behavior. Copy/move commands never replace existing audio; replacing a playlist or exported cover requires `--overwrite`. Failed or cancelled artifact writes retain the previous destination.

## Workflows without CLI equivalents

- Interactive playback, queue management, Now Playing layout and visual effects.
- Window, tray, selection, clipboard and Explorer integration, plus rendered Wrapped dashboard images.

These remain desktop workflows. Their absence does not change the behavior of existing CLI commands.

</details>

### CLI UI

When scanning, the CLI isn't just a boring progress bar:

- **🎬 Scanning Word Animation** — Every 9–13 seconds a new word is picked from a rotating vocabulary of 42 terms (*Analyzing, Scrutinizing, Inspecting, Dissecting, Audio-ing, Fingerprinting, Triangulating…*) and smoothly morphs into place letter-by-letter at ~14 letters/second. Suppressed with `--no-fun`.
- **⭐ Pulsing Star** — A Unicode star breathes in and out (`·` → `✦` → `✧` → `★`) next to the progress bar. Changes color to indicate state: **cyan** = running, **yellow** = paused, **red** = stopping.
- **💡 Random Tips** — One of 16 helpful tips appears ~30% of the time at scan start (e.g. *"Tip: Use --fast to skip dynamic range, true peak & LUFS for quicker scans."*). Suppressed with `--no-tips` or `--no-fun`.
- **🎉 Random Completion Messages** — One of 10 witty messages appears ~25% of the time after a scan finishes (e.g. *"All done! Your ears deserve the truth."*). Suppressed with `--no-fun`.
- **⏱️ ETA Display** — Pass `--eta` to see a live estimated time remaining. Calculated from a rolling 30-second completion window with exponential smoothing. Formats as `ETA <10s`, `ETA 45s`, or `ETA 2m 15s`. Default is off to keep the output clean.

**Results by folder** — Each folder has the same counts as the desktop app. Adaptive display uses the number of matching files across all folders. Change the limits or choose a fixed display in **Settings → Results**.

| Matches | Default terminal listing |
|---|---|
| 1–5 | Detailed shows the full analysis for each file. |
| 6–25 | Classic shows a shorter block with key measurements and flags. |
| 26–200 | Compact shows a table. |
| Over 200 | The scan lists flagged and failed files and summarizes all matches. Use `-v` to see every file. |

Use `--columns` to request a table even for small scans. Smart wrapping keeps long filenames and measurements visible on continuation lines. Use `--wrap middle` to shorten filenames and keep their endings, or `--no-truncate` to let the terminal handle long lines. The browser and live search keep one row per file and preview the selection.

```shell
audioauditor scan "path/to/music" --display classic
audioauditor scan "path/to/music" --columns bitrate,cutoff,lufs,dr --wrap smart
audioauditor scan "path/to/music" --display compact --no-truncate > results.txt
```

These options also work with `results` at the interactive prompt. Redirected text keeps its existing format unless you supply a display or wrapping option on that command. JSON, JSONL and report exports use their own formats.

**Interactive mode** — Run `audioauditor` with no arguments for an everyday menu: scan files or folders, open a report, browse results, return to recent work, or change settings. **More tools** lists every command; typing in either menu searches the complete catalog. Choose **Command prompt** to type commands directly, and use F2 or `menu` to return to the menu. Esc returns to the parent menu or prompt. Redirected input keeps the plain prompt.

The prompt keeps the results of your last scan or report:

| Command | What it does |
|---|---|
| `search` or `/` | Opens a search bar that filters as you type. ↑↓ choose a file, Enter shows its details, Esc closes it |
| `search <words>` | Lists matching files. Filters: `status:fake`, `folder:<name>`, `ext:flac`, `is:ai`, `is:clip`, `is:stereo`, `is:error`, `is:mqa`; numbers such as `bitrate>=256`, `duration<3:00` or `dr<8`. `-ext:mp3` leaves matches out |
| `results [-v]` | Shows the last scan or report again |
| `open <n>` / `open <name>` | Shows full details for a row of the last listing, or for a file name |
| `export -o <file>` | Saves the last results without rescanning |
| `history [clear]` | Shows or clears saved command history |
| `whats-new` | Reads CLI changes and explains where familiar actions are found; a brief startup notice appears once when the guide changes |
| `cache status` | Shows the effective CLI cache setting and the shared cache location |
| `cache on` / `cache off` | Saves the CLI caching preference independently of the GUI |
| `cache clear` | Asks before clearing scan results shared with the GUI; unattended clearing requires `--yes` |

↑↓ recall earlier commands, and Tab completes command names and file or folder paths. Commands that contain keys, tokens or secrets are never saved to history.

**Scan caching** defaults to on. The CLI's **Settings → Remember previous scan results** can apply a choice for the session or save it as the default. `--cache` and `--no-cache` override caching for one command, with explicit flags taking precedence over session and saved defaults. Turning caching off skips scan-cache reads and writes while keeping existing entries. The GUI has its own preference, but both interfaces use the same cache file. Reports, checkpoints and scan recovery are separate and can still save results. `scan --changed` and cache-based spectrogram `--scanned`/`--unscanned` filters require caching; add `--cache` for that command.

**Use it from any terminal** — The CLI installer adds `audioauditor` to PATH. For a downloaded copy, run `AudioAuditorCLI-win-x64.exe path add` (or `./AudioAuditorCLI-linux-x64 path add`). This copies it to a per-user folder as `audioauditor` and, on Windows, puts that folder on PATH. No administrator rights are needed. `path remove` undoes it.

**AI Detection Parity** — CLI detail output and JSON include the evidence-aware assessment, detector outcomes, and confidence alongside compatibility verdict fields such as `aiVerdict` and `aiConfidence`. Review the evidence and checked regions; a confidence value is not a universal probability that audio was made by AI.

### Build from Source

This repository contains the Windows application, CLI and shared engine. The [v3.0.1 source archive](https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.1/AudioAuditor-3.0.1-Source.zip) also includes the Linux desktop beta and packaging scripts. See the [FAQ](#faq) for why that matters.

**Clone, then build the Windows GUI:**

```bash
git clone https://github.com/Angel2mp3/AudioAuditor.git
cd AudioAuditor
dotnet build "Audio Quality Checker.sln" -c Release
```

> Name the solution explicitly. The repository root contains both a solution file and a project file, so a bare `dotnet build` stops with `MSB1011: Specify which project or solution file to use`. The shipping solution builds WPF, CLI, and Core; local test projects are built and run separately.

To produce the same single-file portable `.exe` the releases ship (Windows only):

```bash
dotnet publish AudioQualityChecker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

### Build the Linux desktop beta

Extract the [v3.0.1 source archive](https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.1/AudioAuditor-3.0.1-Source.zip) and open its AudioAuditor-3.0.1 directory. Install the .NET 10 SDK. For ARM64, replace `linux-x64` with `linux-arm64`.

```sh
dotnet publish AudioAuditor.Avalonia/AudioAuditor.Avalonia.csproj -c Release -r linux-x64 --self-contained true -o out/linux
./out/linux/AudioAuditor.Avalonia
```

Keep the output directory together. See the archive's BUILD.md for optional tools and distribution packages.

### Build the CLI

The CLI is a separate project and builds on **Windows, Linux, and macOS** — it has no WPF dependency. One command produces a self-contained single-file binary with no .NET runtime needed on the target machine:

```bash
dotnet publish AudioAuditorCLI/AudioAuditorCLI.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

Swap `-r` for the platform you want:

| Target | `-r` value | Prebuilt release? |
|--------|-----------|-------------------|
| Windows x64 | `win-x64` | ✅ Yes |
| Linux x64 | `linux-x64` | ✅ Yes |
| Linux ARM64 | `linux-arm64` | ✅ Yes |
| macOS Intel | `osx-x64` | ❌ Build it yourself |
| macOS Apple Silicon | `osx-arm64` | ❌ Build it yourself |

The macOS targets are declared in the project file but are not attached to releases yet. The `macOS CLI` GitHub Actions workflow runs portable regression tests, publishes both architectures, checks startup and built-in assertions, and analyzes a generated WAV through each published executable. Local macOS verification is still needed for native tools, terminal integration, and Gatekeeper-approved distribution.

The binary lands in `AudioAuditorCLI/bin/Release/net10.0/<rid>/publish/`. Add `-o <folder>` to send it somewhere else.

> **Note on optional sidecar tools:** the repository does not include the FFmpeg or cambia binaries (they are third-party executables, not our code). A from-source build works fine without them, but encoded conversion requires optional FFmpeg setup, while `checklog` requires cambia. Native TrueHD/MLP-to-WAV conversion does not require FFmpeg. See `third-party/ffmpeg/README.txt`.

### Run

```bash
dotnet run --project AudioQualityChecker.csproj
```

Or open `Audio Quality Checker.sln` in Visual Studio with .NET 10 support and press **F5**.

---

## Usage

### TrueHD and extended formats

AudioAuditor reads raw `.thd`, `.truehd` and `.mlp` streams with its managed C# decoder. Scanning, playback, spectrograms and 24-bit PCM conversion share that decoder. TrueHD Verification shows the selected presentation, channel labels, Atmos metadata summary, conformance, decoded-lossless checks and checks not performed. Recovered audio with gaps remains incomplete and cannot produce a successful conversion or delete the original.

Open **Settings > Extended Formats** to enable optional FFmpeg tools, or select an existing executable. Setup downloads a verified LGPL package built from signed official FFmpeg release source. No administrator access or PATH changes are needed. These tools enable additional formats, encoded conversion and stream-copy extraction from TrueHD containers. Files that no built-in decoder can play, such as WavPack, Monkey's Audio, TAK, DTS and IAMF, play through FFmpeg with seeking, with multichannel audio downmixed to stereo. FFmpeg runs as a separate executable under its own license.

The same page has **Get OptimFROG…** (opens the official OptimFROG site), **Select installed OptimFROG…** and **Find OptimFROG automatically** for `.ofr` and `.ofs` playback and analysis. Without an installed OptimFROG decoder, those files show as metadata only.

The CLI provides `ffmpeg status|install|remove` and `truehd tracks|verify <file>`. Use `--truehd-track <stream index>` and `--truehd-presentation <0-3>` to choose a container track and presentation. The default is the first TrueHD/MLP track and highest available presentation; ordinary playback uses the stereo presentation or a supported speaker downmix. PCM conversion does not retain encoded Atmos objects.

1. **Add Files** — Open **Add**, choose **Files…** or **Folder…**, or drag & drop audio files/folders directly onto the window
2. **Analyze** — Files are automatically analyzed on import with throttled parallelism; status shows as Real, Fake, Optimized, Unknown, or Corrupt; the status bar displays counts for each category
3. **Filter** — Use the status filter dropdown to show only files with a specific status (Real, Fake, Unknown, Corrupt, Optimized) or search by name/artist/path
4. **Inspect** — Click a file to view its spectrogram and full analysis details in the bottom panel
5. **Play** — Double-click or right-click → Play to start playback with the built-in player
6. **Search** — Click any music service button in the toolbar to search for the selected track online
7. **Export** — Click the **Export ▾** dropdown to save analysis results (CSV, TXT, PDF, XLSX, DOCX) or batch-export spectrograms
8. **Spectrograms** — Right-click → Save Spectrogram to export an individual labeled PNG
9. **Settings** — Adjust themes, play options (crossfade, normalization, spatial audio, rainbow visualizer), music service buttons, EQ, integrations, export format, and performance limits

### Keyboard & Interaction
- **Drag & Drop** — Drop audio files, folders, or archives (`.zip`, `.rar`, `.7z`, `.tar`, `.tgz`) anywhere on the window. Archives are auto-extracted, scanned, and cleaned up
- **Column Rearranging** — Drag any DataGrid column header left or right to reorder the layout; the new order is reflected in exports
- **Column Header Right-Click** — Hide individual columns or show all columns back
- **Auto-Hide Columns** — Columns for disabled features (e.g., AI Detection) automatically hide to reduce clutter
- **Folder Grouping** — Files are grouped by folder with collapsible headers
- **Shift + Scroll** — Horizontal scroll in the file list

| Shortcut | Action |
|----------|--------|
| `Space` | Play / Pause |
| `Enter` (in the library) | Play selected file |
| `Delete` (in the library) | Remove selected file from list |
| `F6` / `Shift+F6` | Move between main interface areas |
| `Tab` / `Shift+Tab` | Move between controls in an area |
| `Ctrl+O` / `Ctrl+Shift+O` | Add files / add a folder |
| `Ctrl+,` | Open Settings |
| `Ctrl+F` | Focus the search bar |
| `Ctrl+E` | Edit the selected file's metadata |
| `Ctrl+Shift+M` | Open the metadata workspace |
| `Ctrl+Shift+V` | View the selected file's spectrogram |
| `Ctrl+Shift+S` | Save spectrograms for the selected files |
| `Shift+F10` / Menu key | Open the file context menu |
| `Escape` (in search box) | Clear search and refocus grid |
| Left / Right | Navigate the focused control; seek 5 seconds on a seek bar or outside controls |
| Up / Down | Navigate the focused control; change volume outside controls |
| Page Up / Down (on a seek bar) | Seek forward / backward 30 seconds |
| `M` | Mute toggle |
| Media Play/Pause | Play / Pause |
| Media Next | Next track |
| Media Previous | Previous track (restart if >3s in, go back if <3s) |
| Media Stop | Stop playback |

**Customize file-action shortcuts** in **Settings → Keyboard Shortcuts**. Select **Change**, press a key combination, and the assignment is saved immediately. **Clear** removes an assignment; **Reset** restores that action's default; **Reset All Shortcuts** restores all file-action defaults. Reserved keys and conflicting assignments are rejected. Custom file-action assignments take priority over the default main-window shortcuts while the library has focus. Assigning another shortcut to Play or Remove from List keeps the built-in Enter or Delete key.

File shortcuts use the current selection while the main library is visible. They leave text entry, open menus, dialogs, and other full-window panels alone, and follow the same file-availability and pending-AI protections as menu clicks. Saving one spectrogram opens the existing PNG Save dialog; selecting multiple files opens the folder export dialog.

The file context menu also supports **underlined menu letters**, following normal Windows keyboard navigation. Open it with **Shift+F10** or the **Menu key**, then press **M, E** for Metadata → Edit Metadata, **S, S** for Spectrogram → Save Spectrogram, or **S, V** for Spectrogram → View Spectrogram. These menu letters are separate from direct shortcuts such as Ctrl+E.

- **Search Box** — Filter by filename, artist, title, path, extension, or status; use the status dropdown to filter by analysis result; additional **Mismatched Bitrate** filter shows files where actual bitrate < 80% of reported
- **Context Menu** — Right-click opens 5 submenus, plus Open File Location / Copy Path / Copy File Name at the top level:
  - **Favorites** — Star/unstar, Move Up, Move Down
  - **Metadata** — Batch Edit Tags, Batch Metadata Enrichment, Transfer metadata from another folder, Write Analysis to Files, Strip Metadata, Batch Rename, Quick Rename, Auto Rename (to "Artist - Title" or "Title - Artist"), Write Replay Gain, Write Track and Album Replay Gain
  - **Analyze / Identify** — Identify with AcoustID, Compare Waveforms, Compare Spectrograms, Find Duplicates, Audio Baseline, Check CD Rip Log, Find Sheet Music
  - **Spectrogram** — View Spectrogram, Save Spectrogram, View Album Cover
  - **File Operations** — Copy to Folder, Move to Folder, Save to Playlist
- **Save Album Cover** — Save the original full-quality embedded cover art from the View Album Cover popup, the cover panel next to the spectrogram (right-click), or the metadata editor
- **Double-click spectrogram** — Save as PNG
- **Click volume icon** — Toggle mute
- **Scroll-to-Playing** — The file list automatically scrolls to the currently playing track when filters change

### Player Behavior
- **Playback History** — The Previous button first walks back through your playback history before falling back to the list order
- **Restart vs Go-Back** — Pressing Previous when >3 seconds into a track restarts it; pressing it again (or when <3s in) goes to the previous track
- **Consecutive Failure Skip** — If a file fails to load, the player auto-advances past it (max 3 consecutive failures to prevent infinite loops)

### Scan & Analysis
- **Pause/Resume Scanning** — Click the ⏸/▶ button during analysis to pause and resume without losing progress
- **Re-entrant File Adding** — Drop files while a scan is already running and they'll join the current scan batch
- **Archive Drag-Drop** — Drop `.zip`, `.rar`, `.7z`, `.tar`, `.tgz` files directly and they'll be auto-extracted, scanned, and cleaned up

### System Tray
- **Close to Tray** *(optional, off by default)* — Closing the window minimizes to the system tray instead of exiting
- **Dark-Themed Tray Menu** — Right-click the tray icon for a dark-themed menu matching the app aesthetic

---

## Settings Overview

Settings live in seven tabs. Visualizer options sit inside the **Appearance** tab and Performance options inside **Cache & Files**; they are listed separately below only because there are enough of them to be worth calling out.

| Section | Options |
|---------|---------|
| **Appearance** | Color Theme (10 themes + Custom Theme editor), App Font (built-in list or your own `.ttf`/`.otf`), Playbar Theme (11 + Follow Theme), Visualizer Theme, Rainbow Visualizer Bars, Color Match with per-area scope (backgrounds / buttons & icons / text) and independent Queue and Settings toggles, Full Volume Visualizer, Reduce Motion, Now Playing visuals & background mode, Now Playing "Look Up This Song" services, optional toolbar buttons |
| **Playback** | Auto-Play Next, Audio Normalization, Crossfade (1–30s), Crossfade on Manual Skip, Gapless Playback, Spatial Audio, Loop Mode, Lyrics Auto-Save |
| **Analysis** | Toggle individual detectors (Silence, Fake Stereo, DR, True Peak, LUFS, Clipping, MQA, Resolution, HDCD, 8D, AI, BPM, Rip Log), Silence Threshold, Edge Skip Zone, Frequency Cutoff Allow, Flag Likely Hi-Res Upsampling as FAKE, Always Full Analysis |
| **Visualizer** | Mode selection (6 modes), Auto-Cycle toggle with speed (5–60s), Custom cycle mode list, Independent theme, Full Volume rendering |
| **Cache & Files** | Scan Cache, Quick Rename Patterns, Default Folders, Focus Newly Added Songs, Session Restore, Battery Saver, Clear Favorites, Clear Cache, Reset Layout |
| **Export** | Default export format (CSV, TXT, PDF, XLSX, DOCX) |
| **Integrations** | Multi-service scrobbling (Last.fm, Libre.fm, ListenBrainz, Maloja) with thresholds, blacklist & pause, Discord Rich Presence, Offline Mode, AcoustID Fingerprinting |
| **Performance** | Scan concurrency — Auto, Low, Medium, High, Maximum; Soft memory target — Auto, Low, Medium, High, Very High, Maximum; Hardware acceleration (Auto / Force software) |
| **About** | Version and build info, update check, open-source credits and licenses |

---

## Data & Privacy

AudioAuditor is designed with privacy in mind:

| Data | File | Location |
|------|------|----------|
| Theme preference | `theme.txt` | `%AppData%\AudioAuditor\` |
| Settings & options | `options.txt` | `%AppData%\AudioAuditor\` |
| Analysis result cache | `scan_cache.db` | `%AppData%\AudioAuditor\` |
| Favorites | `favorites.json` | `%AppData%\AudioAuditor\` |
| Custom themes | `custom-themes.json` | `%AppData%\AudioAuditor\` |
| EQ profiles | `eq-profiles.json` | `%AppData%\AudioAuditor\` |
| Now Playing layout profiles | `np-layout-profiles.json` | `%AppData%\AudioAuditor\` |
| Album-art color cache | `np_color_cache.json` | `%AppData%\AudioAuditor\` |
| Listening stats *(Wrapped — opt-in)* | `stats.json.gz` | `%AppData%\AudioAuditor\` |
| Session restore & crash recovery | `last_session.json`, `recovery_pending.json` | `%AppData%\AudioAuditor\` |
| Anonymous install ID *(Resemble opt-in only)* | `install_id.txt` | `%AppData%\AudioAuditor\` |
| API keys & credentials *(all services)* | `session.dat` *(DPAPI-encrypted)* | `Documents\AudioAuditor\` |
| Live analysis rows | Memory; optional scan cache and session files | Cached results can include metadata and paths; session restore records source paths |
| Audio queue | Memory only | Not persisted — cleared on exit |
| Spectrograms | Memory only | Only saved if user explicitly exports |

`options.txt` stores theme names, boolean flags, service slot names, custom URLs/icons, EQ gains, scrobble thresholds, the per-song scrobble blacklist, and performance targets. It contains no credential secrets, but paths, URLs, and song information can still be private. Every API key and credential the app holds is stored separately and **encrypted with Windows DPAPI** (AES-GCM with a keychain-held key on macOS and Linux) in `session.dat` in your Documents folder: the four scrobble services (Last.fm, Libre.fm, ListenBrainz, Maloja) plus Discogs, fanart.tv, Spotify, YouTube, AcoustID, Discord, and your own COSMIC, OpenAI, and Resemble keys if you set them. The install ID is only created if you turn on the Resemble check; it is a random GUID (not derived from any machine info) that the AudioAuditor proxy uses for rate limiting.

The table above lists what AudioAuditor keeps between sessions. It also writes a few incidental files: scrobbles waiting to be sent (`unsent_scrobbles.json`, song details and play times, no sign-in data), crash logs (`crash-*.txt`, enabled by default; can be disabled in Settings), a donation-prompt day counter (`usage-days.txt`), an integrity log, a gapless-playback trace, downloaded `fpcalc.exe` for AcoustID, and any fonts you import — all under `%AppData%\AudioAuditor\`. Archive extractions and decode scratch files use the temp folder. Cleanup is attempted after use; crashes or interrupted shutdowns can leave files behind.

**Network calls** — AudioAuditor makes network requests only in these specific situations:

| Trigger | Destination |
|---------|-------------|
| Click a music service search button | Opens the configured service (Spotify, Tidal, etc.) in your browser |
| Discord Rich Presence enabled | Discord IPC (a local process). Album art, when a Last.fm key is set, is fetched from `ws.audioscrobbler.com` |
| Scrobbling enabled *(per service)* | Last.fm / Libre.fm / ListenBrainz / your Maloja server |
| COSMIC AI detection *(opt-in)* | `cosmic.audio`. **The complete audio file is uploaded** with your COSMIC API key and the file's name. A confirmation is shown before each scan unless you disable it. Retention, quotas, and billing depend on the service's current [privacy policy](https://cosmic.audio/privacy.html) and [plan](https://cosmic.audio/pricing.html) |
| Resemble PerTh verification *(opt-in)* | `app.resemble.ai`. **The complete audio file** (up to 25 MB, with a generic filename) is uploaded directly with your Resemble API key, and every request asks for zero-retention mode, so Resemble deletes the media after analysis. Detect and Watermark analysis can both incur charges |
| OpenAI SynthID verification *(opt-in)* | `api.openai.com`. With eligible endpoint access, a supported file up to 60 seconds/50 MiB is uploaded directly; otherwise up to three 20-second mono excerpts are uploaded. Per-file confirmation is the default; persistent batch verification is a separate setting. See OpenAI's current [data controls and retention policies](https://developers.openai.com/api/docs/guides/your-data) |
| AcoustID fingerprinting *(user-initiated)* | `api.acoustid.org` + `musicbrainz.org`. First use also downloads `fpcalc` from `github.com` |
| Metadata enrichment / auto-tag *(user-initiated)* | `musicbrainz.org`, `itunes.apple.com`, `coverartarchive.org`, and — when enabled — `api.deezer.com`, `www.theaudiodb.com`, `api.discogs.com`, `webservice.fanart.tv`, `accounts.spotify.com`, `api.spotify.com`, `www.googleapis.com` |
| Lyrics lookup | `lrclib.net`, `music.163.com` |
| Lyric translation | `api.mymemory.translated.net` — **the lyric text is sent to this third party** |
| Sheet music lookup *(user-initiated)* | `imslp.org` |
| Update checks and optional automatic updates | `api.github.com`, `github.com`, and GitHub release asset hosts. Version comparison happens locally. Automatic updates are off by default |
| Security and serious safety advisories *(independent setting)* | `raw.githubusercontent.com` for the signed AudioAuditor advisory feed. Affected versions are matched locally; no library or installed-version identifiers are sent |

**Offline Mode** blocks built-in online requests. Music-service links open in a separate browser, whose network access is controlled by that browser.

- **No automatic remote telemetry** — Wrapped listening statistics are optional and stored locally. Local crash logging is enabled by default and can be disabled
- **Local storage controls** — settings, caches, logs, imported fonts, and optional tools use disk space; clear caches from Settings
- **Local analysis stays local** — only explicitly enabled remote features upload data; those uploads are governed by the named provider's current data policy

---

## Project Structure

The codebase is organized into three shipped projects — the **WPF desktop app**, a
platform-independent **`AudioAuditor.Core`** engine, and a cross-platform **CLI** — with large
classes split into focused `partial` files (shown below as `Name(.Aspect/.Aspect).cs`).

```
AudioAuditor/
├── App.xaml / App.xaml.cs                    # WPF entry point — single-instance + GPU/render-mode bootstrap
├── GlobalUsings.cs                           # Shared global using directives
├── AudioQualityChecker.csproj                # WPF desktop app (Windows)
├── Audio Quality Checker.sln                 # Solution
├── CHANGELOG.md  ·  LICENSE (GPL-3.0-only)
│
├── AudioAuditor.Core/                        # Platform-independent engine — shared by the app and CLI
│   ├── Models/                               # AudioFileInfo, CustomThemeDefinition, NpLayoutProfile
│   ├── Abstractions/                         # Settings interfaces (decouple Core from the WPF app)
│   └── Services/
│       ├── AudioAnalyzer(.Quality/.Loudness/.BpmDetector/.Optimizer/.FullFilePass).cs  # analysis engine + FFT/spectral DSP (partials)
│       ├── AiWatermarkDetector.cs · ExperimentalAiDetector.cs · CosmicDetectionService.cs  # AI detection
│       ├── MqaDetector.cs · AcoustIdService.cs · FlacReader.cs · AudioFormatReaders.cs
│       ├── LyricService.cs · MetadataEnrichmentService.cs · ExportService.cs · Equalizer.cs
│       ├── SpatialAudioProcessor.cs · CueSheetParser.cs · ShuffleEngine.cs · SmartRenameService.cs
│       ├── FavoritesService.cs · ScanCacheService.cs · IntegrityVerifier.cs · UpdateChecker.cs
│       ├── DiscordRichPresenceService.cs · TranslateService.cs · EqProfileManager.cs
│       ├── SessionRestoreService.cs · LocalCrashLogger.cs · LocalStatsCollector.cs · CustomThemeStore.cs
│       ├── RipLogCheckService.cs · AudioConversionService.cs · SheetMusicLookupService.cs  # external-tool + lookup features
│       ├── BatchFieldEditService.cs · PastedMetadataService.cs · SourceJunkCleaner.cs · AnalysisTagWriteService.cs
│       ├── FileRenamer.cs · FilenameMetadataParser.cs · MinimalPdfWriter.cs · AppVersion.cs
│       ├── SelfChecks.cs · AiScoringSelfCheck.cs  # assert-based checks, run via the CLI `selfcheck` command
│       └── Scrobbling/                       # IScrobbler + Last.fm / Libre.fm / ListenBrainz / Maloja + ScrobbleManager
│
├── Services/                                 # Desktop-only services (WPF)
│   ├── AudioPlayer(.Crossfade/.Gapless/.Preload).cs   # NAudio playback (partials)
│   ├── ThemeManager(.Brushes/.NowPlaying/.Persistence/.Scrobbling/.Visualizer/.Performance).cs  # theme engine (partials)
│   ├── AnimationPolicy.cs                     # Reduce Motion / Battery Saver gate
│   ├── SpectrogramGenerator.cs · MiniVisualizerRenderer.cs · SmtcService.cs
│   └── WrappedExportService.cs                # Wrapped dashboard → PNG / JPEG / PDF
│
├── Windows/                                  # WPF windows & UI (partial-class heavy)
│   ├── MainWindow(.Spectrogram/.Waveform/.MusicServiceSearch/.Overlays/.TitleBar/.Tray/.Wrapped).cs
│   ├── Np*.cs                                # Now Playing — NpCore, NpColors(.Animations/.GlowPulse/.Underwater),
│   │                                         #   NpLyrics, NpEqualizer, NpSearch, NpScrobbleWidget, NpLayout, …
│   ├── SettingsWindow(.Performance/.NowPlaying/.Scrobbling/.NpServices/.CustomThemeEditor).cs
│   ├── MiniPlayerWindow · CreditsWindow · WelcomeDialog · AiEvidenceWindow · AiCapabilityWindow
│   └── Spectrogram / Waveform / Metadata / BatchRename / Duplicate / Queue dialogs
│
├── AudioAuditorCLI/                          # Cross-platform CLI (Windows / Linux / macOS)
│   └── Program(.Commands/.ConsoleUI/.Interactive).cs   # analyze, export, metadata, info, spectrogram, interactive
│
├── Converters/StatusConverters.cs           # XAML value converters (status, bitrate, MQA, AI colors)
├── Third.Party.Notices/                     # Bundled open-source license texts
└── Resources/                               # App icon + service logos
```

Active projects remain at the repository root. Managed codec and worker sources are in `AudioAuditor.TrueHd/` and `AudioAuditor.TrueHd.Worker/`. Public regression suites generate their own fixtures and do not require private recordings.

---

## Interactive Code Tour

Explore the project architecture in an interactive graph — click any node to see what it does, or take the guided tour.

<p align="center">
  <a href="https://audioauditor.org/#code">
    <img src="https://img.shields.io/badge/Explore_the_Codebase-Interactive_Code_Tour-4f50c6?style=for-the-badge&logo=googlechrome&logoColor=white" alt="Interactive Code Tour"/>
  </a>
  <br/><br/>
  <img width="1441" height="812" alt="Interactive code tour" src="https://github.com/user-attachments/assets/7a34623f-b58e-4f6a-926b-2185a2ddbf30" />
</p>

---

## Technology

| Technology | Version | Usage |
|------------|---------|-------|
| [**.NET 10**](https://dotnet.microsoft.com/) | 10.0 | Application runtime and SDK |
| [**WPF**](https://github.com/dotnet/wpf) | — | Windows Presentation Foundation UI framework |
| [**NAudio**](https://github.com/naudio/naudio) | 2.2.1 | Audio playback, decoding, FFT analysis, BiQuadFilter EQ, crossfade, sample provider pipeline |
| [**NAudio.Vorbis**](https://github.com/naudio/Vorbis) | 1.5.0 | Ogg Vorbis decoding via NAudio |
| [**Concentus.OggFile**](https://github.com/lostromb/concentus) | 1.0.6 | Managed Opus audio decoding |
| [**NLayer**](https://github.com/naudio/NLayer) | 1.16.0 | Pure-managed MPEG/MP3 decoder — MP3 analysis on Linux/macOS and as a Windows fallback |
| [**TagLibSharp**](https://github.com/mono/taglib-sharp) | 2.3.0 | Audio metadata and tag reading (artist, title, bitrate, sample rate, BPM, Replay Gain, AI detection) |
| [**ClosedXML**](https://github.com/ClosedXML/ClosedXML) | 0.104.2 | Excel XLSX export with styled cells and formatting |
| [**SharpCompress**](https://github.com/adamhathcock/sharpcompress) | 0.48.0 | Archive extraction support |
| [**SkiaSharp**](https://github.com/mono/SkiaSharp) | 2.88.9 | Cross-platform 2D graphics for CLI spectrogram PNG generation |
| [**Microsoft.Data.Sqlite**](https://github.com/dotnet/efcore) | 10.0.15 | Scan cache and audio fingerprint storage (bundles SQLite through SQLitePCLRaw) |
| [**truehd / truehdd**](https://github.com/truehdd/truehdd) | truehd 0.7.2 / truehdd 0.6.2 | Managed TrueHD/MLP parser, verifier and PCM decoder; C# port and modifications by Angel2mp3 |
| [**DiscordRichPresence**](https://github.com/Lachee/discord-rpc-csharp) | 1.2.1.24 | Discord Rich Presence client for playback status |
| [**Last.fm**](https://www.last.fm/api) / [**Libre.fm**](https://libre.fm/) / [**ListenBrainz**](https://listenbrainz.org/) / [**Maloja**](https://github.com/krateng/maloja) | — | Multi-service scrobbling and Now Playing updates |
| [**AcoustID / Chromaprint**](https://acoustid.org/) | — | Audio fingerprinting via fpcalc + MusicBrainz lookup |
| [**FFmpeg**](https://ffmpeg.org/) (optional) | 9.0.2 managed package | Separate executable for conversion, container extraction and fallback decoding; verified setup or existing-installation discovery |
| [**cambia**](https://github.com/rokkhonorg/cambia) (optional) | — | External CD rip-log checker; supported Avalonia packages include a verified binary, and existing installations are supported |
| [**c2patool / c2pa-rs**](https://github.com/contentauth/c2pa-rs) | 0.27.15 | Offline validation of C2PA Content Credentials and asset bindings |
| [**AudioSeal**](https://github.com/facebookresearch/audioseal) | 0.2.0 | Optional local waveform-watermark detector pack |
| [**PerTh**](https://github.com/resemble-ai/Perth) | 1.0.1 | Optional local perceptual-threshold watermark detector pack |
| **CPython + pinned Python runtime packages** | 3.13.15 | Separately distributed detector-pack runtime; complete component inventory and original notices are included with the pack |
| [**IMSLP**](https://imslp.org/) | — | Public-domain sheet music search via the MediaWiki API |
| **Windows DWM API** | — | Native title bar color theming via `DwmSetWindowAttribute` |
| **Windows SMTC** | — | System Media Transport Controls for media overlay integration |

---

## FAQ

<details>
<summary><strong>Why does Windows warn me with a blue "Windows protected your PC" screen?</strong></summary>

<br>

That's **Microsoft Defender SmartScreen**, and it is not a virus warning. It appears because AudioAuditor's binaries are not code-signed.

Code signing requires an Authenticode certificate — an ongoing yearly cost, and the OV/EV certificates that actually suppress the warning are the expensive tier. AudioAuditor is free, has no paid version and no ads, and is developed by one person in their spare time, so that cost isn't currently carried. On top of that, SmartScreen reputation is earned through download volume, which means even a signed build shows the warning until enough people have installed it — and the reputation partially resets with each new release.

To run it anyway: click **More info** → **Run anyway**.

**If you'd rather verify than trust**, you have real options — this is exactly why the project is open source:

1. **Check the hash.** Every release publishes an `AudioAuditor.exe.sha256` file. Compare it against your download:
   ```powershell
   Get-FileHash .\AudioAuditor.exe -Algorithm SHA256
   ```
   If it matches the published hash, the file you have is the file that was released.
2. **Scan it.** Upload the binary to [VirusTotal](https://www.virustotal.com/) and see the results from ~70 engines at once. Unsigned .NET single-file executables sometimes trip heuristic false positives from one or two engines — the aggregate view is the useful one.
3. **Read the source.** The [release source archive](https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.1/AudioAuditor-3.0.1-Source.zip) includes both desktop applications, the CLI and the shared engine.
4. **Build it yourself.** If you trust nobody, compile it — see [Build from Source](#build-from-source). A build you produced from source you can read requires zero trust in me or in any binary I publish.

Finally: only download from [audioauditor.org](https://audioauditor.org/) or [GitHub Releases](https://github.com/Angel2mp3/AudioAuditor/releases). Any other mirror is unofficial and unverified.

</details>

<details>
<summary><strong>Do I need to install .NET or any other runtime?</strong></summary>

<br>

No. The published GUI and CLI builds are self-contained — the .NET 10 runtime is bundled inside the executable. That's part of why the download is comparatively large.

The .NET SDK is only needed if you want to build from source.

</details>

<details>
<summary><strong>Is it actually free? What's the license?</strong></summary>

<br>

Yes. You may use, modify and redistribute AudioAuditor, including commercially, under [GPL-3.0-only](LICENSE). When you distribute covered binaries, provide the corresponding source under the GPL.

There is no paid tier, no feature locked behind a purchase, no advertising, no account or sign-up, and no trial period. Support via [Ko-fi](https://ko-fi.com/angelsoftware) is entirely optional and unlocks nothing.

</details>

<details>
<summary><strong>Does AudioAuditor upload my music or phone home?</strong></summary>

<br>

**Not unless you turn on an online AI check.** Spectral inspection, transcode detection, and optional loudness, dynamic range, and local AI checks run on your CPU, and your files stay where they are.

The exceptions are the three online AI checks: **COSMIC**, **OpenAI SynthID verification**, and **Resemble PerTh verification**. Each is opt-in, off by default, needs your own API key for that service, and explains what is sent before it runs. They upload audio because the analysis happens on that service's servers. If you would rather nothing was ever uploaded, leave them off — the other AI detection modes are entirely local.

Beyond that, AudioAuditor makes network requests only for features that inherently require them, and only when you use them: AcoustID fingerprint lookups (user-initiated), metadata enrichment and cover-art lookups (user-initiated), lyrics and lyric translation, scrobbling (if you enable and log in), Discord Rich Presence, and the update check.

AudioAuditor does not train generative models or send automatic remote telemetry. Optional Wrapped statistics remain local. Audio sent to an enabled remote provider is governed by that provider's current policies. See [Data & Privacy](#data--privacy) for the per-feature network and storage details.

</details>

<details>
<summary><strong>How much should I trust the Real / Fake verdict?</strong></summary>

<br>

Treat it as **strong evidence, not proof**. AudioAuditor infers a file's history from what its audio actually contains — spectral cutoffs, energy above the cutoff, encoder artifacts, and per-channel spectral measurements. That's a very good indicator, but no tool can read a file's true provenance from the audio alone, because the information genuinely isn't there.

A verdict of **Fake** means "this file's spectral signature is consistent with having been lossy at some point." Legitimate reasons a real lossless file can look suspicious include a genuinely band-limited master, a deliberate lowpass applied during mastering, source material recorded on limited equipment, and older releases that were legitimately mastered from a lossy or band-limited source. Conversely, a careful transcode at very high bitrate can be harder to catch.

The practical workflow: use the verdict as a filter, then **look at the spectrogram** before you delete or re-download anything. A hard horizontal line at 16 kHz across the whole track is a very different picture from a natural rolloff, and the spectrogram viewer makes that difference obvious in about a second.

</details>

<details>
<summary><strong>How reliable is the AI-generated music detection?</strong></summary>

<br>

It's marked **BETA** for a reason. Read the evidence type, detector, provider,
confidence, and checked regions rather than treating the colored cell as a verdict
about a creator.

Cryptographically valid C2PA provenance and a decoded provider watermark are much
stronger than declared metadata, a statistical model, or a spectral indicator, but
even supported detectors can miss edited, transcoded, older, or third-party output.
**No supported signal** does not mean human-made. Invalid provenance is an integrity
warning, not proof that a file is AI-generated. Use **View AI Evidence...** and an
official provider detector when the result matters; do not use one scan as the sole
basis for an accusation, takedown, or refund claim.

</details>

<details>
<summary><strong>Does it run on Linux or macOS?</strong></summary>

<br>

**The CLI does.** It's a full-featured command-line tool covering scanning, exports, metadata, spectrograms, renaming, duplicate finding, and AcoustID identification. Prebuilt self-contained binaries ship for **Windows x64, Linux x64, and Linux ARM64** — no runtime install needed.

For macOS, no prebuilt binary ships yet. The project declares macOS build targets, but those targets are not regularly tested; see [Build the CLI](#build-the-cli).

**The desktop app has a Linux beta.** It runs on Linux x64 and ARM64 as an AppImage, a .deb package or a .tar.xz archive, with the same analysis engine and settings as the Windows app. As a beta it has had less testing than the Windows app, so please report problems on GitHub. A macOS desktop build is not released yet.

</details>

<details>
<summary><strong>Does the CLI give the same results as the GUI?</strong></summary>

<br>

Both use the analysis engine in `AudioAuditor.Core`. Compare results with matching analysis options, decoder versions, and optional detector components; different defaults or available codecs can change which checks run and what audio they receive.

Some *interactive editing* tools are GUI-only (the Batch Editor's Convert, Clean Up, and Paste-metadata tabs, metadata transfer between folders, Write Analysis to Files, and sheet music lookup), but the analysis itself is identical.

</details>

<details>
<summary><strong>Will it modify or damage my audio files?</strong></summary>

<br>

Analysis is strictly **read-only** — scanning opens your files, reads them, and writes nothing back.

Files are only ever written when you explicitly invoke a tool that is meant to write: tag editing, batch metadata edits, renaming, format conversion, or Write Analysis to Files. Batch rename is preview-first (and the CLI has `--dry-run`), so you see exactly what will change before anything happens.

</details>

---

## Support & Supporters

AudioAuditor is built and maintained in my free time. If you find it useful, consider supporting development so I can keep adding features, improving performance, and squashing bugs.

<a href="https://ko-fi.com/angelsoftware">
  <img src="https://img.shields.io/badge/Support_on-Ko--fi-f26b2e?style=for-the-badge&logo=ko-fi&logoColor=white" alt="Support on Ko-fi"/>
</a>

---

## Contributing

AudioAuditor is an open-source project developed by me in my spare time. Suggestions, feedback, and issue reports are always welcome!

**v3.0 adds new analysis tools and Windows and CLI workflows. Pull requests are welcome.** The pause during the v2.0 rewrite ([issue #6](https://github.com/Angel2mp3/AudioAuditor/issues/6)) is over.

Read the [contributor guide](CONTRIBUTING.md) for build commands, a code map, compatibility rules, and how to prepare a focused pull request. Bug fixes and documentation corrections are useful starting points.

---

## Credits & Acknowledgments

### Artwork

- **Logo** — ParsecFirefly

### Bundled Components

| Library | License | Usage |
|---------|---------|-------|
| [**NAudio**](https://github.com/naudio/naudio) by Mark Heath | MIT | Audio playback, waveform reading, sample provider pipeline, FFT analysis, crossfade mixing, and all audio I/O |
| [**NAudio.Vorbis**](https://github.com/naudio/Vorbis) by Andrew Ward | MIT | OGG Vorbis audio file decoding and playback support |
| [**NLayer**](https://github.com/naudio/NLayer) by Mark Heath & Andrew Ward | MIT | Pure-managed MP3/MPEG decoder — enables MP3 analysis on Linux/macOS (and as a Windows fallback) |
| [**Concentus & Concentus.OggFile**](https://github.com/lostromb/concentus) by Logan Stromberg | MIT/BSD | Pure managed Opus audio decoding for .opus file support |
| [**TagLibSharp**](https://github.com/mono/taglib-sharp) by Mono Project | LGPL-2.1 | Reading and writing audio metadata tags across all supported formats (ID3v2, Xiph Comment, APEv2, M4A atoms) |
| [**ClosedXML**](https://github.com/ClosedXML/ClosedXML) by ClosedXML Contributors | MIT | Excel workbook generation with styled cells, headers, and auto-fit columns |
| [**discord-rpc-csharp**](https://github.com/Lachee/discord-rpc-csharp) by Lachee | MIT | Discord Rich Presence client for showing playback status |
| [**SkiaSharp**](https://github.com/mono/SkiaSharp) by Microsoft / Mono | MIT | Spectrogram PNG generation in the CLI |
| [**truehd / truehdd**](https://github.com/truehdd/truehdd) and [**OAMD**](https://github.com/truehdd/oamd) by Rainbaby | Apache-2.0 | TrueHD/MLP parsing, verification and PCM decoding. C# port and modifications by Angel2mp3. |
| [**SharpCompress**](https://github.com/adamhathcock/sharpcompress) by Adam Hathcock | MIT | Archive extraction support (ZIP, RAR, 7Z, TAR) |
| [**Microsoft.Data.Sqlite**](https://github.com/dotnet/efcore) by Microsoft | MIT | Scan cache and audio fingerprint storage |
| [**SQLitePCLRaw**](https://github.com/ericsink/SQLitePCL.raw) by Eric Sink / SourceGear | Apache-2.0 | Native SQLite library for every supported platform |
| [**SQLite**](https://sqlite.org) | Public domain | Embedded database engine behind the scan cache |
| [**System.Security.Cryptography.ProtectedData**](https://github.com/dotnet/runtime) by Microsoft | MIT | Windows DPAPI protection for stored credentials (scrobble sessions and API keys) |
| [**c2patool / c2pa-rs**](https://github.com/contentauth/c2pa-rs) by Content Authenticity Initiative | MIT OR Apache-2.0 | Local C2PA Content Credentials validation |

The c2patool notice includes a hash-verified inventory of all 453 components in
the official Windows SBOM, alongside both c2pa-rs license choices.

### Optional AI Detector Pack

The detector pack is distributed separately from the application. Its manifest
covers every model, runtime file, and original wheel license.

| Component | License | Usage |
|---|---|---|
| [**AudioSeal**](https://github.com/facebookresearch/audioseal) by Meta Platforms | MIT | Local waveform-watermark detector model and architecture |
| [**PerTh**](https://github.com/resemble-ai/Perth) by Resemble AI | MIT | Local perceptual-threshold watermark detector model and architecture |
| **CPython, PyTorch, NumPy, and pinned runtime packages** | Multiple | Complete versions, license expressions, upstream links, and retained original notice locations are listed in Third.Party.Notices/AI-Detector-Pack-THIRD-PARTY-NOTICES.txt |

### Optional External Tools

These programs are optional. Supported Avalonia packages include verified
fpcalc and cambia executables; existing installations can also be used.

| Tool | License | Usage |
|---|---|---|
| [**FFmpeg**](https://ffmpeg.org/) by the FFmpeg team | LGPL-2.1-or-later recommended | Optional executable for conversion, container extraction and fallback decoding |
| [**Chromaprint / fpcalc**](https://github.com/acoustid/chromaprint) by Lukas Lalinsky and contributors | MIT / LGPL-2.1 | AcoustID audio fingerprinting; verified in supported Avalonia packages or supplied from an existing installation |
| [**cambia**](https://github.com/rokkhonorg/cambia) by arg274 | MIT | CD rip-log checker; verified in supported Avalonia packages or supplied from an existing installation |

### Fonts

Bundled with the cross-platform build only. The Windows app's font picker lists families already installed on your system and ships no font files of its own.

| Font | License | Usage |
|------|---------|-------|
| [**Selawik**](https://github.com/microsoft/Selawik) by Microsoft | SIL OFL 1.1 | Optional app font you can pick in Settings |
| [**Inter**](https://github.com/rsms/inter) by The Inter Project Authors | SIL OFL 1.1 | Default app font on Linux and macOS |

### Framework & Platform

| Technology | By | Usage |
|------------|-----|-------|
| [**.NET 10**](https://github.com/dotnet/runtime) | Microsoft | Application runtime |
| [**WPF**](https://github.com/dotnet/wpf) | Microsoft | UI framework — all windows, controls, data binding, styling, and rendering |

### Algorithms & References

- **MQA Codec Reverse-Engineering** — MQA detection is ported from our own [MQA-Toolkit](https://github.com/Angel2mp3/MQA-Toolkit) Python project. The underlying codec reverse-engineering (the 36-bit sync word and original-sample-rate decoding) is the work of Stavros Avramidis — [**purpl3F0x/MQA_identifier**](https://github.com/purpl3F0x/MQA_identifier) (Apache-2.0) — and [**Dniel97/MQA-identifier-python**](https://github.com/Dniel97/MQA-identifier-python)
- [**Cooley-Tukey FFT Algorithm**](https://en.wikipedia.org/wiki/Cooley%E2%80%93Tukey_FFT_algorithm) — The radix-2 FFT implementation is based on the classic Cooley-Tukey algorithm for spectral analysis
- [**Fisher-Yates Shuffle**](https://en.wikipedia.org/wiki/Fisher%E2%80%93Yates_shuffle) — Modern Fisher-Yates algorithm used for fair deck-based shuffle ensuring every track plays once per cycle
- [**NAudio Documentation & Samples**](https://github.com/naudio/NAudio/tree/master/Docs) — Referenced for `AudioFileReader`, `WaveOutEvent`, `BufferedWaveProvider`, `MixingSampleProvider`, FFT windowing, and `MediaFoundationReader` usage patterns
- [**TagLib# API Reference**](https://github.com/mono/taglib-sharp) — Referenced for multi-format metadata extraction patterns
- [**LAME MP3 Encoder Lowpass Specifications**](https://wiki.hydrogenaud.io/index.php?title=LAME) — Lowpass filter frequency thresholds per bitrate used as reference for bitrate estimation from spectral cutoff detection
- [**Microsoft DWM API Documentation**](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/nf-dwmapi-dwmsetwindowattribute) — Used for `DWMWA_USE_IMMERSIVE_DARK_MODE` and `DWMWA_CAPTION_COLOR` title bar customization
- [**Head-Related Transfer Function (HRTF)**](https://en.wikipedia.org/wiki/Head-related_transfer_function) — Concepts referenced for spatial audio crossfeed, interaural time delay, and head shadow simulation
- [**Last.fm API**](https://www.last.fm/api) / [**Libre.fm**](https://libre.fm/) / [**ListenBrainz**](https://listenbrainz.org/) / [**Maloja**](https://github.com/krateng/maloja) — Scrobbling protocols and authentication flows (Audioscrobbler 2.0 for Last.fm/Libre.fm; ListenBrainz submit API for ListenBrainz/Maloja)
- [**MusicBrainz**](https://musicbrainz.org/), [**Discogs**](https://www.discogs.com/), [**AllMusic**](https://www.allmusic.com/), [**Rate Your Music**](https://rateyourmusic.com/) — Metadata search integration targets

---

## License

AudioAuditor 3.0.1 is free software under the [GNU General Public License, version 3 only](LICENSE) (GPL-3.0-only). It comes without warranty. You may redistribute and modify it under that license.

[Download the corresponding source for v3.0.1](https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.1/AudioAuditor-3.0.1-Source.zip). Earlier releases retain the terms under which they were distributed. The [TrueHD library](AudioAuditor.TrueHd/LICENSE) retains its Apache-2.0 license and [attribution](AudioAuditor.TrueHd/NOTICE). Other third-party components retain their own licenses. See [Third.Party.Notices](Third.Party.Notices/).

> **Trademark & Brand Notice:**
> The software license grants no trademark rights in the AudioAuditor name or logo. Do not present a modified build as an official release. The website, domain and separate brand artwork are outside the software license.

---

<p align="center">
  <a href="#top"><kbd>⬆️ Back to Top</kbd></a>
</p>

<p align="center">
  <sub>Built with ❤️ by Angel for audiophiles who care about quality</sub>
</p>
