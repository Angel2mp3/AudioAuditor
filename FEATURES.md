# AudioAuditor feature reference

The complete feature list, moved out of the [README](README.md) so that page stays a short tour. The in-app **Guide** explains what each result means.


### Core Analysis
- **Fake Lossless Detection** — Flags spectral evidence consistent with a lossy source in a lossless file. Cutoffs and encoder artifacts are indicators of encoding history, not proof; band-limited masters can also look suspicious
- **Deep Transcode Check (MDCT frame alignment)** — Optional, off by default. Catches the case a frequency cutoff cannot judge: an encoder run without a lowpass leaves content all the way to the top, so there is no spectral edge to measure, but the audio still carries the codec's quantisation grid. Re-running the codec's transform at every sample alignment makes that grid reappear. Verified against ffmpeg AAC at 320 kbps; it cannot see Opus or MP3 sources, Apple-encoded AAC, or anything resampled after decoding, and it never marks a file Fake on its own — it downgrades to Unknown
- **Spectral Frequency Analysis** — FFT-based spectral analysis (4096-point, Hanning-windowed) estimates the effective frequency cutoff of your audio
- **Clipping Detection** — Digital clipping scan with percentage and sample-count reporting; the full-file clipping pass also checks for peaks scaled down by up to 0.5 dB, reported as "SCALED (dB, %)"
- **Audio Defect Scanner** — Optional checks for suspected clicks/pops, dropouts, stuck samples, short repeated audio blocks and abrupt cuts. Review timestamped findings on a decoded waveform, jump to markers on the playbar, and listen through the main player. Separate from corruption checks; intentional sounds can resemble defects.
- **MQA Detection** — Identifies MQA and MQA Studio encoded files, reports original sample rate and encoder info
- **Bit-Depth and Hi-Res Evidence** — On by default. The Resolution column shows how many bits of a 20-, 24- or 32-bit lossless file actually carry audio, so 16-bit audio padded into a 24-bit file reads "16 of 24 bits used". Lossless files above 48 kHz also show whether the spectrum stops at a wall that points to upsampling from 44.1 or 48 kHz. These are evidence, not proof of original resolution: dither and processing fill the low bits, and a band-limited recording looks the same as an upsample. The bit-depth part never changes the quality verdict
- **HDCD Detection and Decoding** — Optional, off by default. Finds HDCD-encoded audio in 16-bit, 44.1 kHz stereo lossless files and reports peak extend, gain adjustment, transient filter use and code errors. Decoding is available in the Batch Editor's Convert tab and with `convert --decode-hdcd`, which writes 24-bit lossless output. Both need the optional extended-format tools (FFmpeg)
- **8D Audio Detection** — Optional, off by default. Finds "8D" mixes, where the sound circles around your head, by following how the left/right balance moves over the whole track: a steady, repeating rotation for most of the song reads "8D" with its rotation time, a weaker or partial one reads "Possible 8D". Ordinary stereo mixes, ping-pong delays and short autopan effects are not flagged. Can be written to tags as `AUDIOAUDITOR_8D`
- **AI Audio Evidence (BETA)** — Combines trusted C2PA claims, decoded waveform watermarks from an optional local detector pack, editable metadata/byte markers, eight experimental acoustic checks, and separately enabled remote checks. AudioSeal and PerTh identify watermark families; WavMark requires a pack that includes it and Thorough mode. OpenAI verification requires eligible API access, an API key, and upload consent; no local Google audio-SynthID decoder is included. [COSMIC](https://cosmic.audio/) provides an optional statistical estimate. The AI column names the evidence found rather than treating every service-name match as verified detection
- **Optimizer Detection** — Detects files that have been processed through audio "optimizers"
- **Reported and Detected BPM** — Keeps BPM tags separate from an optional, independent tempo estimate, even when a tag already exists. Shows uncertainty and disagreements without automatically changing tags. Detection costs additional CPU. Generated timing references do not establish accuracy on every recording.
- **Replay Gain** — Extracts and displays Replay Gain metadata from tags, and writes track gain or track and album gain. Opus files use the R128 fields that the Opus standard defines
- **Comprehensive Metadata** — Artist, title, sample rate, bit depth, channels, duration, file size, and bitrate (reported vs. actual)
- **Fake Stereo Detection** — Flags duplicated mono channels and stereo patterns consistent with artificial widening
- **True Peak Measurement** — Inter-sample true peak level (dBTP) using 4× oversampling, displayed in a dedicated column
- **LUFS Measurement** — Integrated loudness (LUFS / LKFS) per ITU-R BS.1770 with K-weighting
- **Dynamic Range (DR)** — Follows the common DR meter: 3-second blocks, the loudest 20% of each channel against its second-highest peak
- **Loudness Range (LRA) and Peak-to-Loudness Ratio (PLR)** — Measured alongside LUFS. LRA follows EBU Tech 3342 and shows how much the loudness varies across a track in LU: heavily compressed masters read low, classical and film music read high. PLR is the true peak minus the integrated loudness in dB, a quick read on how much headroom a master kept. Both are opt-in grid columns (Settings → Analysis → Columns & Features), appear in the CLI details, JSON and every export, and need tracks of at least 3 seconds. Rows analyzed by an earlier version show "-" until they are refreshed
- **CD Rip Log Checking** — Scores EAC, XLD, and whipper logs through the optional external cambia tool. The opt-in Rip Log column finds nearby logs; it does not inspect the waveform for clicks, stuck samples, or ripping errors
- **Silence Detection** — Detects excessive silence gaps with configurable threshold (default 500 ms) and edge skip zone to avoid false positives on intros/outros
- **Frequency Cutoff Allow** — Files whose cutoff meets or exceeds a configurable Hz threshold (default 19,600 Hz) are not flagged as low-quality upconverts
- **Strict Hi-Res Upsampling Verdict** — On by default. **Flag likely hi-res upsampling as FAKE** treats a steep 44.1/48 kHz source-limit wall in a higher-rate lossless file as FAKE. Turn it off to have Resolution report the evidence separately without changing Quality. Applies to new scans and reanalysis
- **Always Full Analysis** — Force a complete sample pass even when individual detectors are disabled
- **AcoustID Fingerprinting** — Identify unknown tracks via audio fingerprint against the AcoustID/MusicBrainz database; auto-downloads fpcalc
- **Improved Bitrate Analysis** — Avoids simplistic "320 kbps" labeling for files with steep lowpass filters using a band-energy-drop method; lossless formats (FLAC/WAV/AIFF/APE/WV) report their actual file data rate instead of a lossy-equivalent estimate
- **Custom FLAC Decoder** — Managed FLAC decoder provides a fallback for supported FLAC streams that NAudio cannot decode natively
- **Full Metadata Editor** - Full menu for editing, adding, or removing metadata in an audio file, including search buttons to auto-search for the metadata for you
- **Update Checker** — Optionally silently checks for updates in the background each time the program starts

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

### Built-in Audio Player
- Full playback controls — Shuffle, Previous, Rewind 5s, Play/Pause, Forward 5s, Next
- **Shuffle mode** — Toggle shuffle to play tracks in random order; works with auto-play next, manual next/prev, and queue
- Animated waveform progress bar with smooth edges
- Volume control with mute toggle (click speaker icon)
- Click-to-seek slider with drag support
- Auto-play next track and queue system
- **Crossfade** with configurable duration (1–30 seconds) and **7 curve types** — Equal Power, Linear, Natural, Smooth Step, Fast Fade, Slow Blend, and Sequential (no overlap). Optional **Crossfade on Manual Skip** toggle. Pausing pauses both tracks and the fade
- **Gapless Playback** — Preloads the next track to reduce transition gaps; results depend on formats, decoders, and output devices
- Audio normalization toggle (peak-based, targets −1 dB)
- **Hi-res audio support** — Native playback of high sample-rate audio (96 kHz, 192 kHz, etc.) with automatic fallback resampling if the device can't handle the native rate
- **Spatial Audio** — Headphone crossfeed that shares the low end between the ears with a small interaural delay, so hard-panned music is less tiring. Treble is untouched; choose Light, Medium or Strong
- **10-band Parametric Equalizer** — 32 Hz to 16 kHz with ±12 dB per band, soft clipping protection, bands above a file's range skipped, collapsible panel, per-band reset, built-in presets, and custom profile save/delete
- **Seek Safety Protection** — Multi-layered audio safety system prevents loud pops or static when seeking
- **Loop Modes** — Cycle between Loop Off, Loop All, and Loop One with a single button
- **Seek Tooltip** — Hovering over the seek slider shows a live time preview that follows your cursor
- **Favorites** — Star any file to mark it as a favorite; favorites always sort to the top and persist across sessions
- **Main Window Color Match** — Optionally tint the entire UI dynamically from the currently playing track's album art
- **Offline Mode** — Disable built-in online requests with a single toggle. Links opened in a separate browser use that browser's connection
- **Lyrics Save & Auto-Save** — One-click export of fetched timed lyrics as `.lrc` files, or enable auto-save
- **Mini Player** — A compact, draggable, **always-on-top** floating window (toolbar button) with cover art, title/artist, transport, seek, volume/mute, and shuffle. It has its own optional inline **Circles** visualizer that runs independently of the main window, and it remembers its style, ColorMatch toggle, and size/position across restarts

### Now Playing Panel
- **Immersive full-panel view** — Click the album cover or press the expand button on the playbar to open a two-column Now Playing panel: album art with color-matched glows on the left, synced lyrics on the right
- **Configurable background effects** — Choose Off, Color Drift, Stars, Rain, Snow, **Leaves**, or **Underwater**. Stars include independent per-star twinkle/parallax and occasional shooting stars; Rain has wind-blown streaks with optional lightning; Snow uses soft drifting flakes; Leaves tumble and sway on the wind; Underwater is a calm deep-sea scene with rising bubbles, drifting light shafts, swaying seaweed, and occasional fish. Effect density, lightning frequency, flake/leaf size, and a global animation speed are all adjustable with theme-matched sliders
- **Album Color-Match Theming** — Dominant colors extracted from the album art are applied to the panel background, glows, visualizer accent colors, and even the **Windows title bar** (via DWM) for a fully cohesive look
- **Color Cache** — Extracted album-art palettes are cached in `%APPDATA%\AudioAuditor\np_color_cache.json` to reduce repeat extraction when Color Match is enabled. Entries use hashed keys rather than file paths. Clear the cache from Settings → Cache & Files
- **ColorMatch eyedropper** — Pick up to three colors directly from the album cover to override the extracted palette for the current track; right-click the eyedropper to reset
- **Synced Lyrics** — Automatic time-synced lyrics from multiple sources: embedded tags, local `.lrc` files, LrcLib, and Netease Music. Lyrics auto-scroll and highlight the current line, and show ♪ during longer instrumental breaks; click any line to seek directly to that timestamp. Cycle through providers with the source button. Drag-and-drop `.lrc` files onto the panel to load them
- **Explicit vs Clean detection** — Reads a version hint from tags (title markers like `(Explicit)`/`[Clean]`/`(Radio Edit)`, ID3v2 `iTunesAdvisory`, MP4 `rtng`) and ranks lyric search candidates so explicit tracks don't get clean lyrics (and vice-versa). A **"Wrong version?"** button in the lyrics header toggles Explicit↔Clean and re-fetches
- **Censored-lyrics auto-fallback** *(opt-in)* — When a provider returns lyrics with profanity masked by `*****`/`#####`, AudioAuditor automatically tries the next provider for a clean copy
- **Look Up This Song** — The Now Playing magnifier has its **own** configurable search-service list (up to 6, with custom URLs/icons), separate from the main window's toolbar buttons; one button seeds it from your main-window setup
- **Focused Lyrics mode** — Keep the active synced lyric line clear while inactive lines are softly blurred for easier reading during playback
- **Lyrics Off Mode** — Hide lyrics completely to show only album art + visualizer
- **Lyrics Translation (beta)** — Real-time translation into any supported language; auto-detects the source language or lets you set it manually
- **Karaoke Mode (beta)** — Word-by-word highlighting that illuminates each word as it's sung with smooth color transitions
- **Next Track / Artist Preview** — Displays the upcoming track or current artist below the album cover; click to toggle between the two
- **Dedicated Seek Bar** — Full drag-and-seek slider inside the Now Playing panel with no position jumping while dragging
- **Visualizer Placement** — Choose between a full-width visualizer bar above the playbar or a compact strip under the album cover
- **Visualizer Drag-Resize** — Grab the handle between the album art and lyrics to resize the visualizer strip from 40–400 px
- **Layout Customization** — Adjust album cover size and position, title and artist text size and position, lyrics panel size and position, and visualizer size and position via a live-preview popup organized into collapsible sections. All layout preferences persist across sessions
- **Layout Profiles** — Save named layouts; profiles are **visualizer-aware**, capturing separate windowed/fullscreen × visualizer-on/off arrangements (sizes, offsets, visualizer height & placement) so one saved look adapts to every mode
- **Album Cover Glow slider** — Size the halo around the cover from off (`0`) through the default soft glow up to a large bloom (`2.0`); the breathing pulse respects the scale and the setting persists
- **Auto-Scaling Layout** — The cover, visualizer, and surrounding layout scale proportionally when the visualizer is toggled on or off, so a single slider setting looks right in both modes without needing separate profiles
- **NP Control Bar** — Shuffle, Loop, Auto-Play, Visualizer, Visualizer Placement, Lyrics Off, Translate, Karaoke, Color Match, Queue, and Settings buttons — all directly accessible from the panel
- **Queue Button & Popup** — Opens the full Queue window with Move Up / Move Down reordering, plus an **Up Next** preview showing the next tracks

### Spectrogram Viewer
- Full-resolution spectrogram generation with logarithmic frequency scaling (20 Hz – Nyquist)
- **Linear frequency scale** — Toggle between logarithmic and linear frequency axis
- **L-R difference channel** — View Left minus Right channel spectrogram to reveal stereo differences; persists across sessions
- **Jump to end** — Zoom into the last 10 seconds of a recording to inspect fade-outs and tail content
- **Mouse wheel zoom** — Scroll to zoom in up to 20x on the spectrogram for detailed inspection; horizontal scrollbar for panning; click the zoom indicator to reset
- **Large viewer** — Opens fitted to the window with Hz, time and level axes that stay in view while you zoom and pan. Press **Expand** on the small spectrogram to open it with the same channel, scale and end view. Hover anywhere for the time, frequency and level; choose Mono, Left, Right or L-R; set the level floor and ceiling; switch High-Fidelity; show lines at 16, 19 and 20 kHz. Long renders show their progress as a percentage
- **Playback playhead and seeking** — The large viewer follows the current track's playback position, including while paused. Click a point in the spectrogram to seek there; zoom, pan, End view and CUE track offsets are preserved
- **Cutoff line** — The large viewer and exported images mark the frequency the scan measured for that file with a labelled dashed line: "Detected cutoff" when the spectrum falls off a wall, "Highest content" when it doesn't
- **CUE tracks** — Selecting a track from a CUE sheet shows only that track, with its time axis starting at 0:00
- 4096-point FFT with a Kaiser window by default, which keeps the area above a lossy cutoff clean; Blackman-Harris and Hann are also available. Optional **Hi-Fi mode** uses a 16384-point FFT for enhanced detail
- **Levels in dBFS** — A full-scale sine reads 0 dBFS at any FFT size and with any window, so recordings can be compared directly. The default range runs down to −130 dBFS for visibility into low-level content
- Five color maps: classic (black → blue → purple → red → orange → yellow → white), Magma, Inferno, Viridis and grayscale
- Frequency axis labels (20 Hz → 20 kHz)
- **In-memory LRU cache** — Up to 30 spectrograms cached for instant re-opening
- Export individual spectrograms as labeled PNG files
- Batch export all spectrograms to a folder
- Double-click spectrogram to save
- **View Spectrogram** — Right-click any file to open a dedicated fullscreen spectrogram window with Log/Linear, Mono/L-R, Full/End toggles, and a Save button
- **Compare Spectrograms** — Select two files and open a side-by-side full-resolution spectrogram view with:
  - **Stacked** — Top/bottom layout with Fit/Full zoom toggle
  - **dB difference** — Vertical slide-to-merge with a level map of the overlap region: black where the files match, red where A is louder and blue where B is louder, reaching full color at 30 dB; includes horizontal Offset slider for alignment and Merge slider for blend control
  - **Wipe** — Draggable vertical splitter revealing one file on the left and the other on the right

### Real-time Audio Visualizer
- 64-band FFT frequency visualizer; frame rate depends on rendering settings, workload, and hardware
- **6 visualizer modes** — Bars, Mirror, Particles, Circles, Scope, VU Meter
- Smooth attack/decay animation with per-mode rendering
- Log-frequency bar distribution matching human hearing
- **Independent visualizer theme** — Choose a separate color theme for the visualizer, follow the playbar, or set the playbar to **Follow Theme** and match the app color theme automatically
- **Auto-cycle mode** — Automatically rotate between selected visualizer modes on a configurable timer (5–60 seconds)
- **Full volume rendering** — Optional mode that renders the visualizer at full intensity regardless of the current volume level
- Theme-aware accent colors across all modes
- Toggle between spectrogram and visualizer views

### Batch Editor

The Batch Editor is one window with five tabs, opened from the grid's right-click menu with any number of files selected. Every tab previews its changes before anything is written, and per-file backups are optional throughout.

- **Manual Edit** — Set any tag field (title, artist, album, album artist, year, genre, composer, comment, disc) across the whole selection at once. Only the fields you tick are written, so everything else is left untouched. Includes track-number tools (one fixed number, or auto-numbering in list order) and full cover-art control: pick one image for all, fetch covers online per album, or strip covers entirely. A one-click "Fill missing fields online" searches the metadata providers and applies high-confidence matches to empty fields only.
- **Auto-Tag** — Searches MusicBrainz, iTunes, Deezer, TheAudioDB, AcoustID, and Cover Art Archive on open, with optional Discogs and fanart.tv once you supply a token. Files report success or failure as each one finishes, cover thumbnails stream into the list, and an "unmatched" button explains exactly which files could not be matched and why. Understands soundtracks and compilations, and can embed a streaming link in the comment field.
- **Rename** — The custom-pattern engine with tokens (`{artist}`, `{title}`, `{albumartist}`, `{track3}`, `{disc}`, `{genre}`), case modifiers, configurable track padding, find/replace, and inline-editable proposed names. Whole-name transforms for case, spaces, and stripping `(feat. …)` apply in both manual and smart modes and are remembered between sessions.
- **Convert** — Converts the selection between MP3, FLAC, WAV, AAC/M4A, OGG Vorbis, Opus, WMA, and AIFF using FFmpeg, carrying tags and embedded cover art across where the target format supports them. Per-codec quality and bitrate controls, a choice of output folder or in-place conversion, and overwrite / delete-original options. **Decode HDCD (writes 24-bit)** restores the extended dynamic range of HDCD-encoded CD audio. FFmpeg runs as a separate process. If FFmpeg is unavailable, the tab offers verified setup; native TrueHD/MLP-to-WAV conversion remains available; everything else keeps working.
- **Clean Up** — Strips download, source, and sponsor junk out of free-text tag fields: "downloaded from …", "ripped using …", bare website names, and promo calls-to-action in the Comment and Title fields. Conservative by design — only the matched span is removed rather than the whole field, a Title is never emptied, and a field with no junk in it is left completely untouched. Optionally wipes the Comment field outright instead. Every proposed change is previewed before anything is written.

### Metadata Tools
- **Paste metadata** — Paste a blob of text and let AudioAuditor work out what goes where. It recognizes a tracklist (numbered lines or `Artist - Title`, fuzzy-matched to your files, with track number and order as suggestions to review), a CSV or table (one row per file, matched by a filename column or row order), and a single `Field: value` block applied to every file. You can also copy album-level fields and cover art from one well-tagged master file onto the rest.
- **Transfer metadata between folders** — Copy tags and cover art from one folder of files onto another, even across formats. Point it at a source folder whose files are well tagged and it matches each of your loaded files to its counterpart by title and filename, with a positional fallback when the counts line up. Files with no close enough match are left untouched rather than guessed at.
- **Write analysis to files** — Write AudioAuditor's own measurements back into the audio files: a dedicated custom tag per metric plus a single human-readable summary line in the comment field. Pick exactly which metrics to write. Tags go into the containers a file already carries, so a FLAC does not come back with an ID3 tag stapled to it.
- **Batch Metadata Editor** — Select multiple files and fetch missing tags from online providers (MusicBrainz and others). Pick which fields (title, artist, album, album-artist, year, track/disc, genre, composer, lyrics, cover art…) and providers to use, **preview every proposed change** in a grid, then apply. "Missing-only" by default so existing tags aren't clobbered
- **Metadata Strip Tool** — Remove all metadata tags from selected audio files (ID3, Vorbis, APE, M4A)

### Tools & Batch Operations
- **CD Rip Checker** — Score an EAC, XLD, or whipper rip log with the OPS deduction model, showing the 0–100 score and every deduction. Available three ways: a dedicated **Tools → Check CD Rip Log…** window that accepts a dropped `.log` file, the `checklog` CLI command, and an opt-in **Rip Log** scan column that finds the log sitting next to your files automatically.
- **Sheet music lookup** — Right-click a file (or several) → **Analyze / Identify → Find Sheet Music…**, or use the button on the Now Playing bar, to search IMSLP's public-domain catalog for real matches with real download links. Multi-selections step through one at a time. Anything outside that catalog falls back to a one-click web search.
- **Waveform Comparison** — Select two files (Ctrl+Click) and compare waveforms side-by-side with correlation, RMS difference, and peak difference stats. Files are resampled to a common rate and lined up first, with a delay of up to 10 seconds
- **Batch Rename & Organize** — Rename files using patterns (`{artist}`, `{title}`, `{track}`, etc.) with collision detection and optional folder organization
- **Auto Rename from metadata** — Right-click selected files and rename them to `Artist - Title` or `Title - Artist` using tag metadata, with collision checks and safe filename cleanup
- **Duplicate Detection** — Scan your library for duplicates by metadata match (artist + title) and file fingerprint (size + duration), or choose **Match by Audio** to compare what the files actually sound like using Chromaprint fingerprints, which finds the same recording across formats, bitrates and different tags. Each group lists the best copy first with **★ Keep** and the reason (verdict, lossless before lossy, resolution or bitrate, clipping), and every other copy says why it ranks lower. Audio matching uses fpcalc (downloaded on Windows, installed from your package manager on Linux/macOS) and remembers each file's fingerprint until the file changes. Offline Mode blocks the Windows download. CLI: `duplicates --by audio`, with `--json` for scripts
- **Audio Baseline** — Save a fingerprint of the audio stored in each file and check it whenever you like. Reports files whose sound changed, files that may be corrupt (the audio differs although size and date do not), and missing, moved or re-encoded files. Tag and artwork edits are ignored. Saving again never replaces a file that differs; you accept each change yourself
- **Album Checks** — Each folder that holds one album is checked for mixed sample rates or bit depths, lossless and lossy files mixed together, FAKE tracks among genuine ones, missing or repeated track numbers (per disc) and tracks tagged with a different album. The folder header shows the number of issues and its tooltip lists them; the CLI prints them under the scan summary. Folders of unrelated singles are not judged
- **Playlist Import** — Import `.m3u`, `.m3u8`, and `.pls` playlist files; resolves relative and absolute paths
- **Cue Sheet Support** — Import `.cue` files; parses track boundaries and adds virtual entries. Each track is measured on its own part of the image; file-level results such as integrity and MQA come from the image
- **Quick Rename** — Right-click → Add `[Bitrate]` or `[Real Bitrate]` to filenames instantly

### Music Service Integration
- **6 fully configurable slots** — Each toolbar button can be set to any service: Spotify, YouTube Music, Tidal, Qobuz, Amazon Music, Apple Music, Deezer, SoundCloud, Bandcamp, Last.fm, or a fully custom search URL with custom icon
- Click any service button with a track selected to instantly search for it online

### AI Detection (BETA)

Windows scans show ordinary audio results while local waveform watermark checks continue. The AI column marks unfinished checks as pending. Source-file edits, renames, moves and destructive conversions become available after the local check finishes; playback, read-only copies and report exports remain available. Reports saved during a pending check retain an incomplete result. Queue waiting does not count toward the local check's 120-second execution limit.

AudioAuditor separates **verified provenance**, **decoded watermarks**, **provider
verification**, **declared metadata**, **statistical models**, and **acoustic
heuristics** instead of collapsing them into one percentage. Results can still be
wrong or incomplete; they are evidence to review, not proof of who created a file.

The AI column names the strongest result: for example **Verified provenance**,
**Watermark detected - AudioSeal (Meta)**, **SynthID detected (OpenAI)**,
**Likely - COSMIC (87%)**, **Possible - indicator**, or **No supported signal**. That last
result means only that the enabled detectors found no signal they support; it does
not mean the file was made by a person. Invalid C2PA bindings are shown separately
as an integrity warning, and partial/time-out states remain visible.

| Method | What it checks |
|---|---|
| **C2PA / Content Credentials** | Bundled official c2patool validation of the manifest, signature, signer trust, and asset binding. A generative claim is confirmed only when signature and trust both validate |
| **Optional local detector pack** | Hash-pinned Meta AudioSeal 0.2.0 and Resemble AI PerTh 1.0.1 (v1) waveform decoders. Fast skips the neural pack; Standard checks three regions; Thorough checks up to twelve. WavMark runs only in Thorough mode when the installed pack includes it |
| **OpenAI SynthID (opt-in)** | Implemented client for OpenAI's content-provenance API, requiring a key and endpoint access for the account. Per-file confirmation or a separate persistent batch opt-in is required. Longer or unsupported files use at most three short excerpts. A configured key does not verify API access |
| **Metadata and byte patterns** | Named generator/service declarations in parsed tags and representative raw-file regions, with DAW/encoder false-positive filtering |
| **Resemble PerTh v1 + v2 (opt-in)** | Resemble's watermark API with your own Resemble key; the local pack decodes PerTh v1 only |
| **[COSMIC](https://cosmic.audio/) (opt-in)** | AI music detection that analyses the whole recording with a trained model, using your own COSMIC API key. A statistical estimate: it can make a file **Likely** or **Possible**, never **Confirmed**. Recordings under 20 seconds are not judged |
| **Experimental spectral checks** | Supporting acoustic indicators. They cannot produce confirmed provenance or a decoded-watermark result |

Provider attribution is strongest for OpenAI's official verifier and for a valid,
trusted C2PA credential. AudioSeal positives identify its watermark family, but
its open-source encoder means it does not prove a particular commercial product
created the file. The local PerTh score is informational only, because the
speech-trained detector reports false positives on music. Metadata-only matches for Suno, Udio,
ElevenLabs, Google Lyria, and other named generators remain indicators. There is no local Google audio-SynthID decoder. The OpenAI integration checks supported OpenAI output through its remote API; it is not a general detector for Google's generators. See [OpenAI's access requirements and limitations](https://developers.openai.com/api/docs/guides/content-provenance).
Every detector writes structured evidence: provider, signal, outcome, confidence,
model/version, payload, checked regions, local/remote status, timestamp, and details.
Use **Analyze / Identify → View AI Evidence...** to inspect or copy the report.
The same schema is preserved in caches, CLI JSON, exports, and optional analysis tags.

The local detector pack is fail-closed. Its manifest and every payload file must
match the release hashes; extra files, missing files, links, unsafe arguments, or
unexpected worker output disable it. It performs no runtime package/model download.
Silence and low-complexity test signals are reported as unsupported rather than
being interpreted outside the neural models' intended audio domain.


### Export & Reporting

Five export formats, all matching the current DataGrid column layout:

**Export → Export Results** offers **All Results**, **Filtered Results**, and **Selected Results**, with row counts. Filtered and selected exports follow the displayed order; All Results retains load order. Separate saved snapshots of the same file remain separate rows.

Reports are generated in the background while playback and scanning continue. The row list and columns are captured when export is invoked; each row's values are copied during preparation. Results arriving afterward are outside that export. **Cancel Export** stops the operation without replacing an existing report. One report export runs at a time.

| Format | Description |
|--------|-------------|
| **Excel (.xlsx)** | Styled workbook with colored status cells, auto-fit columns, frozen header row |
| **CSV (.csv)** | Standard comma-separated values with proper escaping |
| **Text (.txt)** | Formatted report with box-drawing characters, per-file details, and summary statistics |
| **PDF (.pdf)** | Multi-page PDF with monospaced text layout |
| **Word (.docx)** | Minimal OOXML document with bold headers and summary |

All columns exported including: Status, Title, Artist, File Name, File Path, Sample Rate, Bit Depth, Channels, Duration, File Size, Reported Bitrate, Actual Bitrate, Format, Max Frequency, Clipping, Clipping %, BPM, Replay Gain, Dynamic Range, MQA, MQA Encoder, Resolution, HDCD, 8D, AI, Fake Stereo, Silence, Date Modified, Date Created, True Peak, LUFS, Rip Log.

Windows can reopen these reports through **Add → Files… → AudioAuditor Reports**, drag and drop, or **Open With**. CLI JSON arrays and JSONL result streams can also be opened. Saved rows are appended to the grid, including separate snapshots of the same audio file. Opening a report does not rescan its audio or upload files.

Missing or unreadable audio is listed in a summary popup; the saved results remain viewable. Right-click a row and choose **Analyze / Identify → View Imported Report Details...** to see all saved fields. Playback, analysis, and file changes require accessible source audio. Imported rows are retained when restoring the last session.

Network audio referenced by a report requires approval for that report and share during the current desktop session. **View Imported Report Details...** can request approval again after restoring a session. In the CLI, use `--allow-report-network` to permit network source checks for that command. Offline mode blocks these checks. Device paths and symbolic links are unavailable as report sources; use the source file's direct path instead.

New exports contain exact analysis snapshots alongside their readable content. CSV adds an **AudioAuditor Row v1** column; text reports append a saved-data section; Excel, PDF, and Word keep the snapshot outside the visible report. Older reports restore only the values they contain, which may be rounded or incomplete. Older PDFs edited or recompressed by other software may need to be exported again from AudioAuditor. Reports and expanded document packages have a 512 MiB import limit.

### Queue System
- Dedicated queue window for managing playback order
- Add tracks from the grid via context menu or toolbar button
- Move Up / Move Down reordering, with an Up Next preview that follows playback
- Auto-advance through the queue

### Integrations
- **Discord Rich Presence** — Shows currently playing track, artist, elapsed time, and song duration bar in your Discord status. Fetches album art from Last.fm when available. Includes play/pause state icons and automatic reconnection (toggle in Settings)
- **Multi-Service Scrobbling** — Scrobble simultaneously to **Last.fm**, **Libre.fm**, **ListenBrainz**, and **Maloja** (self-hosted). Each is enabled/authenticated independently in Settings → Integrations and a single play fans out to every active service. **Configurable thresholds** (scrobble-at-percent, scrobble-at-seconds, minimum track length — first rule met fires), anti-duplicate by furthest position reached, a **per-song blacklist** (cross-library by Artist|Title), **Pause All Scrobbling**, one-off "Don't Scrobble", and **Scrobble Now**. Plays that cannot be sent are saved on your computer (up to 1,000 per service) and sent later with their original time. A corner ♫ status widget in the main window shows state (Scrobbling / Paused / Offline / Not connected) and per-service profile links. Credentials are stored encrypted (Windows DPAPI)
- **Windows Media Session (SMTC)** — Publishes now-playing info to System Media Transport Controls so media overlays (FluentFlyout, volume OSD, etc.) display the current track and album art

### Performance Controls

- **Group by Folder** — enabled by default. Turn it off in the main toolbar for a flat view of a large library. The preference survives restarts; sorting, filters, selection, and playback are retained. Results still remain in memory, so the flat view is not an unlimited-size or fixed-memory mode.
- **Refresh** — reanalyzes selected rows, or all loaded rows when nothing is selected, with bounded workers. **Cancel Refresh** retains completed updates. The completion summary and **Refresh Details** distinguish refreshed, failed, timed-out, and skipped files. A failed refresh keeps the previous measurements rather than replacing them with incomplete data.
- **Configurable scan concurrency** — Windows presets use 25%, 50%, 75%, or 100% of logical processors, rounded and bounded by the processor count. These are worker counts, not CPU-utilization caps.
- Auto CPU mode defaults to half your logical processors (clamped 1–16).
- **Soft memory target** — Low is 512 MB, Medium is 1 GB, High is 25% RAM (at least 512 MB), Very High is 50% RAM (at least 1 GB), and Maximum is 75% RAM (at least 2 GB).
- Auto memory mode uses 25% of total RAM (clamped 512–8192 MB).
- When process working-set memory exceeds the target, the app requests a generation-0 collection. It does not pause until memory falls, and actual usage can exceed the target.
- Analysis and spectrogram batch export use these controls. Throughput and responsiveness depend on the files, decoders, enabled checks, and hardware.
- **Reduce Motion** — A single Settings → Appearance toggle that calms the whole app: Now Playing backgrounds, cover glow, lyric transitions, playbar effects, and both the main and mini-player visualizers all stop
- **Battery Saver** — A Settings → Cache & Files performance mode that disables animations to save power: Now Playing backgrounds, visualizer, cover glow, lyric transitions, and waveform & playbar effects all stop. A single **Keep the audio visualizer running** option spares the visualizer if you still want it. Applies live, no restart
- **Hardware-acceleration control** — A render-mode selector (Auto / **Force software (CPU only)**) for machines with flaky GPU drivers, plus a read-out of the detected render tier. Applies on restart

### Theming

10 carefully crafted themes with full UI consistency:

| Theme | Description |
|-------|-------------|
| **Dark** | Classic dark mode with subtle grey tones |
| **Ocean** | Deep navy blues inspired by the sea |
| **Light** | Clean light mode with crisp contrast |
| **Amethyst** | Rich purple tones |
| **Dreamsicle** | Warm orange and cream |
| **Goldenrod** | Bright golden yellows |
| **Emerald** | Lush greens |
| **Blurple** | Saturated blue-purple (Discord-inspired) |
| **Crimson** | Bold reds and deep darks |
| **Brown** | Warm chocolate tones |

Each theme covers window backgrounds, panels, toolbars, headers, DataGrid rows (alternating colors and hover states), scrollbars, buttons, inputs, borders, context menus, dropdown menus, title bar caption color (via Windows DWM), and playbar waveform colors.

**Custom Themes** — Build your own theme in Settings → Appearance: name it, set the palette, and watch a live preview update as you drag the controls. Saved custom themes persist and appear alongside the built-ins in the theme picker, and can be re-edited or deleted (built-ins can't).

**Custom Fonts** — Choose from a built-in font list or add your own `.ttf` or `.otf` file in Settings → Appearance → App Font. The chosen font applies to the main interface; some lyrics and other elements retain their own fonts, and layout varies with the chosen family, and custom files are copied into `%APPDATA%\AudioAuditor\Fonts\` so they keep working even if the original file is moved or deleted.

**ColorMatch Scope** — ColorMatch pulls the interface palette from the current album art. Now Playing and the main window can each be limited to just **backgrounds**, **buttons and icons**, and/or **text** rather than recoloring everything, and the Queue and Settings windows have their own independent toggles instead of following the main window.

### Settings Search

The main results search includes filename, artist, title, album, path, format, and both displayed and internal status names. The independent **Issue** filter combines with search and status filters to show clipping, AI findings, incomplete AI checks, or unavailable report audio. Requested online checks remain incomplete while pending; disabled checks alone do not qualify.

**Copy Path** and **Copy File Name** copy every selected row in displayed order, one per line.
- A search box in the Settings header jumps straight to any setting by name, switching to the right tab and scrolling to highlight the match — no hunting through all seven tabs to find one toggle (Appearance, Playback, Analysis, Cache & Files, Export, Integrations, About)

### Updates and safety notices

Windows automatic updating is optional in **Settings > About**. Verified GUI updates apply on the next launch; CLI updates apply after active commands exit. **Security and serious safety advisories** has a separate setting and displays notices for affected versions. Offline mode prevents update and advisory requests. These notices cannot force an update or change settings.

The standalone **AudioAuditor CLI installer** offers terminal PATH registration. Restart the terminal application after installation, then type `audioauditor` from any directory to open interactive mode. Portable CLI downloads remain available; rename the Windows CLI binary to `audioauditor.exe` and add its own folder to PATH if a global command is wanted without an installer. Keep that folder separate from the GUI executable.

Use `audioauditor updates status`, `audioauditor updates auto on` / `off`, and `audioauditor updates advisories on` / `off` to manage the shared preferences. `audioauditor update` explicitly downloads and prepares a signed Windows CLI update. `--no-auto-update`, `--no-advisories`, `--no-update-check`, and `--offline` suppress the corresponding behavior for a run. Linux portable downloads remain supported; automatic installation is currently Windows-only.

### Built-in Guide

Open **Guide** in the toolbar (or its **More** menu), or **Settings → About → Open guide** for searchable, offline explanations of verdicts, analysis checks, measurements, and scan settings. Help buttons beside analysis controls open the relevant topic. **Quality Details → Understand this verdict** explains a track's status alongside its recorded evidence.

**FAKE** means a suspected transcode or upconversion, not AI-generated audio. For example, saving MP3 audio as FLAC does not restore lost detail. Quality verdicts, integrity verification, and AI evidence answer separate questions; the guide explains their limits and how to investigate a result.

### Your Wrapped
- **AudioAuditor Wrapped** — A single, roomy stats dashboard of your local listening and library stats: files scanned, hours listened, top artists/albums/tracks, unique albums, favorite formats, library quality, active date range/days active, average plays per track, and your most-listened track by time
- **100% local** — Stats are gathered entirely from your own plays/scans/analyses (opt-in collection), never uploaded, and can be reset anytime
- **Toolbar button** — Opens from a present/gift icon in the main toolbar (between Mini Player and the music-service buttons) and fills the current window instead of forcing fullscreen
- **Export** — Save the dashboard as a PNG, JPEG, or one-page PDF straight from the Wrapped window

### Sessions & Recovery

**Settings → About → Copy Diagnostic Information** copies app/runtime/Windows versions, render configuration, analysis-worker count, working set, decoder availability, and local detector status. It does not copy credentials, usernames, machine names, file paths, track metadata, or raw logs, and makes no network requests.
- **Session Restore** — AudioAuditor remembers which files and folders you had loaded and offers to reload them on the next launch
- **Crash Recovery** — A pending-recovery snapshot lets the app repopulate your working set after an unclean exit; can reuse compatible scan-cache results when files are unchanged

### CLI command index

Use `audioauditor --help` to list commands and `audioauditor <command> --help` for options.

| Commands | Use |
| --- | --- |
| `scan`, `info`, `watch` | Analyze files, inspect one recording, or scan audio as it arrives in a folder. |
| `profile`, `view`, `browse`, `results` | Save named analysis settings and display layouts, then explore a session’s results. |
| `export`, `report`, `report diff` | Create reports, reopen saved results, and compare two reports. |
| `metadata`, `rename`, `files` | Read and edit tags, batch rename recordings, and organize files or playlists. |
| `spectrogram`, `compare`, `duplicates`, `checklog` | Inspect audio visually, compare recordings, find duplicate candidates, and score rip logs. |
| `baseline` | Save audio fingerprints and check later whether the sound in a file has changed. |
| `identify`, `lookup`, `sheetmusic` | Identify recordings and look up music services or sheet music. |

### Toolbar Customization
- **Optional toolbar buttons** — Settings → Appearance toggles let you hide the **Your Wrapped**, **Mini Player**, and **music-service** buttons if you don't use them (all shown by default)
- **Open With support** — Drag a file/folder onto `AudioAuditor.exe` or use Windows "Open with… → AudioAuditor" to load audio files, archives, playlists, or folders; if the app is already running, the items are forwarded to the existing window instead of being lost
