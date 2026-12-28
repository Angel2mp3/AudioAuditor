## v3.0.1

### Audio baseline

- **New: Audio Baseline.** Save a fingerprint of the sound in your files and check later whether it has changed. A check lists changed, possibly corrupt, missing, moved and re-encoded files. Editing tags or artwork does not count as a change. Nothing is checked until you ask for it.
- Open it from **Analyze / Identify > Audio Baseline...** in the desktop apps, or use `baseline save`, `check`, `accept` and `forget` in the CLI.

### Scanning

- **DR now follows the common DR meter.** Values are usually 1 to 3 points lower than before and can be compared with DR scores from other tools. LUFS and Replay Gain now follow the BS.1770 filter more closely, which moves most results by less than 0.1 dB. Files with saved loudness or DR results are measured again once.
- **Each CUE track now gets its own results.** Cutoff, verdict, clipping, silence, loudness, DR and the other measurements used to be copied from the whole album image. The first scan of a CUE album takes longer; the results are then remembered. Refresh also works on CUE tracks and follows changes made to the `.cue` file.
- **A check that did not run now shows a dash.** Clipping, silence, fake stereo and MQA used to show a clean result when the check was off or could not finish. JSON output lists these checks under `checksNotRun`.
- **Files saved under the wrong extension are now identified**, such as an MP3 named `.flac`. The Format column shows both, and lossy audio with a lossless extension is marked FAKE. Files already in the scan cache get the label after a refresh.
- WAV files written by streaming programs, which leave the length blank in the header, no longer show CORRUPTED or a duration of several hours. FLAC files without a stored length now get a duration, a verdict and a spectrogram.
- Loudness of 5.1 and other multichannel FLAC files now weights the surround channels and leaves out the low-frequency channel.
- The integrity check no longer reports a healthy FLAC as damaged because it has an ID3 or APE tag. Files marked CORRUPTED for this are scanned again once.
- Skipping silence at the start and end of a file now works at the end too.
- CUE tracks of the same length are no longer listed as duplicates of each other.
- **Some quiet 16-bit recordings at 88.2 or 96 kHz may now show UNKNOWN instead of REAL.** If a sharp drop near 20 kHz persists across the recording but noise obscures the cutoff, the scan explains why it cannot confirm the source. This finding alone never marks a file FAKE.
- AudioAuditor now reads supported mono and stereo 16-bit WAV files with extensible headers directly. This avoids a fallback that could leave files locked after a scan.
- Basic scans of long 16-bit FLAC files can finish faster and allocate less memory. Opus scans also allocate less memory, and full scans of supported 24-bit stereo WAV files can reuse audio already decoded for the MQA check. The same audio checks still run.
- Scans write much less temporary data to your drive for formats that need FFmpeg or OptimFROG, such as WavPack, APE, DTS and AC-3. The audio is now decoded to a temporary file once per file instead of once per check, about a third of the data or less with every check on. Scan results are the same.
- Damaged FLAC files can now keep later audio in the right place when a corrupt frame header interrupts decoding. MKA and WebM files can report the audio bitrate when the container leaves cluster sizes open.
- **Some files will be scanned again once.** This applies to older FLAC and FLA cache entries, including CUE tracks, MKA or WebM entries missing a bitrate, and earlier REAL results that need the new 16-bit check. Saved reports stay intact.
- The Linux desktop now shows saved favorites as scan results arrive, including CUE tracks.
- When a scan pauses for low memory or the Linux desktop cancels a scan, completed results can now be saved even if an earlier save is still running.
- Closing the Windows app during an active or paused scan now lets the scan finish shutting down cleanly. Resetting zoom in the main spectrogram realigns the image and frequency markers.
- On Windows, jumping between folders and dragging the scrollbar in grouped scan results can feel smoother and use less temporary memory.
- On Windows, the app responds sooner to input while preparing a large session restore or checking for FFmpeg at the start of a scan. Fixed a stall that could stop new scan results from appearing.
- On Windows, saved sessions can appear sooner after launch. Changing filters while a search is pending avoids a second refresh of the same results.
- **Length and bitrate are now right for more files.** Raw AAC files, and MP3 files that change bitrate without saying so in their header, could show the wrong length, bitrate and verdict. AC-3 and DTS files now show a bitrate. DSF files no longer end in a burst of noise, which raised their true peak. ALAC audio in `.m4b` and `.m4r` files is recognized as lossless. Affected files are scanned again once.
- Tags in `.m4r`, `.3gp`, `.3g2`, `.alac`, `.bwf` and `.fla` files can now be read and edited.
- `duplicates --json` prints the groups, the copy to keep and the reason. `spectrogram` names the source file of each picture it saves.

### Metadata and reports

- **Editing one tag of an MKA or WebM file no longer removes others.** Changing the album could replace the title or artist, and the reverse. Artist and Album Artist are also read from the right fields.
- **Names with several artists are shown and kept in full.** `North/South` used to appear as `North`, and saving another field could store the short name. Files scanned earlier show the full name after a refresh.
- **New: album Replay Gain.** Choose **Write Track and Album Replay Gain** in the desktop apps or add `--album-gain` to `replaygain` in the CLI. Tracks are measured together as one album, and discs in neighboring folders count as one.
- Opus files now store Replay Gain in the fields that the Opus standard defines (`R128_TRACK_GAIN` and `R128_ALBUM_GAIN`). The older Replay Gain fields are removed from Opus files when a new gain is written.
- Removing Replay Gain from an M4A file that has none no longer fails.
- **Importing a tracklist in the CLI now works when titles are missing from the files.** Files can be matched by track number or by order, and `--match title|number|order` picks the method. In the desktop apps these matches wait for your review.
- CLI previews list each change as `file: field: before -> after`, and an import that matched nothing exits with code 2.
- Years must be between 1 and 9999. Editing a read-only file or a `.tta` file gives a plain reason.
- `metadata show` shows the bitrate for Opus and WebM files and the track and disc totals, and leaves out bit depth for lossy files.
- Writing an analysis summary now keeps separate ID3 comment languages and RIFF comments intact. Repeating the write replaces the previous summary in each comment.
- On case-sensitive drives, changing capitalization no longer leaves backup copies beside a conflicting file. CUE references through linked folders now block standalone renames and moves.
- CUE sheets can now find recordings with accented names in older Windows text files. File operations check for sheets in parent folders. The CLI preserves subfolders when copying or moving a complete CUE group and blocks unsafe moves.
- Repeating a rename no longer adds the same folder sequence or bitrate label again, or increments an existing collision number. Quick Rename skips conflicting bitrate labels for review. Batch Rename checks templates before changing files.
- Filename matching preserves four-digit titles, dotted initials and ordinary words in titles. Copying a filename from another folder can now change capitalization on Windows.
- Stripping ReplayGain now clears track and album gain and peak values from M4A and WMA files.
- Word reports can open when tags contain control characters. Importing the report restores the original text.
- Previews of large CSV and TSV imports match filenames faster. Pasted tracklists also use less memory while checking for similar titles.
- On the Linux desktop, the batch editor waits for a brief pause in typing before refreshing rename previews. Rename stays disabled until the new preview is ready.
- Pasted metadata and delimited imports handle quoted fields more reliably. Rows with missing or ambiguous file matches are skipped with a reason so valid rows can still be applied.
- Writing analysis tags from the CLI can reuse complete, up-to-date scan results. AudioAuditor checks for changes to the source file again before replacing it.
- CSV and Excel exports keep separate audio defects that occur at the same time. Long event details are split across columns to avoid truncation.
- Fixed Windows renames that change only the capitalization of a filename, including undo. Search and shuffle on case-sensitive systems can distinguish tracks whose paths differ only in capitalization.

### Converting and comparing

- Converting to WMA works for sources above 48 kHz and for surround sound, which is mixed down to stereo. **Decode HDCD** works with MP3, AAC, Opus and Ogg output. A failed conversion now gives the reason.
- WAV files made by converting keep the album artist and disc number.
- **Comparing two files now lines them up first.** Copies with a different sample rate or a delay of up to 10 seconds, such as an MP3 made from a WAV file, are recognized as the same recording. The delay and any resampling are shown. Use `compare --exact` for a sample-by-sample comparison without alignment.
- **Tab in the CLI now opens the folder you just typed or pasted**, even with a space after it. It used to list the files of an unrelated folder. Long lists stay within the window, and the prompt no longer starts in the Windows system folder.
- A file or folder path works in the CLI without a command, even when it contains spaces and has no quotes. You can also drop a folder on the CLI program to scan it.
- Pressing Ctrl+C right after starting a CLI scan returns to the prompt instead of closing the program.
- CLI filters accept `-term` to leave files out and number comparisons such as `bitrate>=256` or `dr<8`. A misspelled filter name is reported instead of showing no results.
- **CLI scan results now adapt to the number of files.** Up to 5 files show full details, up to 25 a short block each and up to 200 a table. Larger scans still list only flagged and failed files. Long file names wrap instead of being cut off. Choose a layout with `--display` and `--wrap`, or change the limits in the CLI settings. Redirected output keeps its format.

### Playback, settings and updates

- **Playback can no longer jump far above the volume you chose.** A new limit follows the volume slider, so a damaged file or a fault in an effect cannot play at full level when the volume is low. Volume 0 is always silent.
- **Seeking no longer changes AudioAuditor's level in the Windows volume mixer.** Moving the mixer slider during a seek could be undone, which made playback louder than the level set in Windows.
- In the Windows app, seeking with the left and right arrow keys while paused now moves the seek bar and time right away.
- Audio normalization now raises the level of a playing track gradually instead of in one step.
- Lowering the volume just as a crossfade starts now also lowers the track that is ending.
- Seeking and then changing tracks no longer cuts off the start of the next track. Seeking during a crossfade no longer interrupts the track that is ending.
- Fixed a rare "Audio output stopped" message when one track ran straight into the next with gapless playback.
- A crossfade that starts right after a gapless track change no longer cuts off the track that is playing.
- One damaged sample no longer silences the rest of a track when Spatial Audio or normalization is on.
- A saved volume that cannot be read now starts at 50% instead of 100%.
- **The equalizer no longer creates loud noise with low sample rate files.** Bands above what a file can hold, such as 16 kHz in a 22 kHz recording, are now skipped.
- **A damaged file no longer stops the queue.** Playback moves on to the next track and names the file that ended early. A file that cannot play at all still stops with a message.
- Pausing during a crossfade now pauses both tracks, and resuming continues the fade. The next track also finishes its fade-in when the previous one ends early.
- On the Linux desktop, Loop One no longer fades into the next track.
- On the Linux desktop, turning audio normalization on or off in Settings now applies to the track that is playing.
- **Scrobbles are no longer lost when a service cannot be reached.** They are saved on your computer with their original play time and sent later. Signing out of a service while the app is open deletes the plays waiting for it. **Scrobble Now** respects **Don't Scrobble** and shows its result.
- Lyrics show ♪ during longer instrumental breaks instead of holding the last line, and repeated karaoke lines light up at the right time.
- Gapless playback no longer dips in volume where one track joins the next.
- Shuffle follows the current playable list when tracks change. On Windows, short tracks can advance back to back. Failed opens respect Loop Off, and a failed crossfade no longer retries the same recording before advancing.
- The Windows CLI uninstaller preserves duplicate PATH entries added after installation.
- An error that keeps repeating is now written to the crash logs at most once a minute.
- Closing the Windows app while the Now Playing queue is open no longer causes an error or restarts the app.
- Opening the equalizer on Windows no longer leaves a stray frequency label on it.
- Checking for updates no longer downloads the update file when you already have the latest version.
- Settings can open faster after a scan or a change to column widths and order on Windows.
- The Windows uninstallers now offer to keep or remove shared settings, sign-ins, favorites, history and scan caches. Keeping data is selected by default. The CLI also has an uninstall shortcut in the Start menu.
- Corrected lyric timing for LRC offsets and improved support for synchronized lyrics embedded in MP3 files. Translation errors no longer appear as lyrics.
- If saved credentials cannot be decrypted, you can choose to back up the encrypted original before saving replacements. A temporarily locked file will not prompt a reset.
- Update downloads now retry brief settings-file locks and clean up abandoned downloads without removing an update in use. Offline mode and disabling updates still stop automatic downloads.
- Extended format packages reject entries outside the installation folder. On Linux and macOS, playlists no longer treat Windows network paths as local filenames.
- CLI watch mode skips temporary files created during edits and avoids rescanning a folder just because its contents changed. Shortcut warnings now explain how to enter shifted punctuation.

## v3.0.0

This is a big update: a Linux desktop beta, COSMIC AI detection, a lot more audio formats, spectrograms you can read levels from, and scans you can stop and pick up again. Read "Worth knowing before you update" first, because some results can change.

### Highlights

- Linux desktop beta for x64 and ARM64, as an AppImage, a .deb or a .tar.xz, with the same analysis engine and settings as Windows.
- Scans are saved as they run. An unfinished scan offers to resume at the next launch, and a scan pauses by itself when your PC is nearly out of memory.
- COSMIC, an optional AI music check, replaces SH Labs.
- New formats: TrueHD/MLP, Dolby Digital Plus and Atmos details, xHE-AAC and other AAC profiles, IAMF, MPEG-H and OptimFROG. MKA and WebM files are judged by the codec inside.
- New checks: Loudness Range, album checks, duplicates found by sound, padded 24-bit and upsampled hi-res files, HDCD, 8D audio, audio defects and file integrity.
- Spectrograms are redone: levels in dBFS, a large viewer with a live playhead, and a line showing the cutoff the scan measured.
- The CLI can render spectrograms, search results, reopen saved reports and resume scans, and has many new commands.
- Settings opens much faster, large imports are quicker, and the scan cache is now a database.

### Worth knowing before you update

- **Hi-res upsampling is marked FAKE by default.** **Flag likely hi-res upsampling as FAKE** is on. A lossless file above 48 kHz whose sound stops at a steep wall, where a 44.1 or 48 kHz source would end, is marked FAKE. So some files that used to read REAL can now read FAKE. Turn it off in Settings > Analysis, the first-run setup, the V3 upgrade guide, or with `--no-flag-hi-res-upsample`. Then the evidence only shows in the Resolution column. Once off, it stays off. Reanalyze after changing it.
- **SH Labs is gone.** The free SH Labs service has shut down, for older versions of AudioAuditor too. COSMIC replaces it. On first launch the app removes the old SH Labs settings, saved key, cached results and quota counter, on Windows and Linux. `--shlabs` is still accepted but only prints a notice.
- **Musixmatch is gone as a lyrics source.** It needs a key the app doesn't have, so it could only ever show "no lyrics". The Now Playing source button now cycles through the sources that work.
- **Local AI checks start switched off**, on new installs and when upgrading, and a later choice is kept. In the CLI they stay off unless you pass `--ai` or `--thorough`. The local detector pack is a separate download.
- **Some FLAC results can change.** FLAC analysis now measures exactly the parts of a track it asks for, on every operating system. On Windows its jumps used to land seconds away, so the same FLAC could measure differently than on Linux or macOS. Spectral and BPM numbers can shift, and a few verdicts with them. Results cached by older versions are rebuilt once.
- **More results that can change.** Opus files that use pre-skip, header gain or end trimming are now measured the way they play. True Peak uses a corrected method, so cached values are recomputed once. Silence, dynamic range, true peak, LUFS, bit depth and audio defects now read the whole recording instead of stopping at three minutes, so long tracks take longer. Track ReplayGain (Windows and CLI) now uses gated BS.1770 loudness at the same -18 LUFS target instead of the old RMS estimate, so gain values can differ. Your audio is never changed.
- **More UNKNOWN results.** A short or unmeasurable spectrum no longer counts as proof of a transcode or of genuine audio, so some files that got a shaky REAL or FAKE now read UNKNOWN. ALAC is only recognized from a valid MP4 entry.
- **The scan cache is now a SQLite database**, `scan_cache.db`. An existing `scan_cache.json.gz` is imported the first time and left in place. The database takes more disk space. On Linux and macOS, files are analyzed again once, because analysis now decodes each file in one pass.
- **The CLI starts from your desktop analysis settings** (true peak, LUFS, integrity, BPM, cutoff allowance, hi-res upsampling and the rest). An export without a file extension uses your saved export format. Flags still override a single check, and `--defaults` ignores saved settings for one run. Uploads to online AI services are never inherited and always need their own flag.
- **Playlists ask before touching network shares.** In the CLI use `--allow-playlist-network SHARE`. Offline Mode always blocks them.
- **Your Now Playing setup stays the way you had it** when you update, including your toolbar buttons and the Mini Player button. New installs start with the smaller Balanced toolbar, and with Color Match and the visualizer on.
- Spectrogram colors shift a little, because levels are now true dBFS. The Format column is wider by default (120 px instead of 90) so labels like `.m4a (HE-AAC v2)` fit. A custom theme can't take a built-in theme's name, and an imported one with such a name is saved as "Name (Custom)".
- **Maloja accepts `http://` addresses on your home network.** Internet servers still need `https://`, and Settings on Windows tells you when an address can't be used.
- AudioAuditor remains open source. Starting with v3.0.0, the license changes from Apache 2.0 to [GPLv3 only](LICENSE).

### Scans you can stop and pick up

- Results are saved while a scan runs. Closing the app, a crash or clearing the list mid-scan keeps everything already checked.
- If a scan doesn't finish, the next launch offers to resume it. Files already checked load instantly from the scan cache.
- When your PC is nearly out of memory, the scan pauses and says why. Press play to continue when you're ready.
- The time-left estimate accounts for each file's size and for files the cache already knows, and it pauses with the scan. Importing 20,000 or more new files shows how long the scan should take. Pausing no longer uses up the time limit of files being analyzed, and a paused scan also pauses cached results.
- The end of a big scan no longer freezes the window while statistics are recorded.
- The first-run setup and **Settings > Analysis > Scan speed** label every optional check Quick, Moderate, Slow, Very slow or Varies, so you can see what a check costs before you switch it on. The labels come from timing each check alone on real lossless files, and they show the order of cost on one computer, not exact seconds. BPM, deep integrity verification and audio defects are the slow ones. Local AI models are marked Varies because it depends on which models you have.
- If the files you add would take about five minutes or more, and skipping the slower checks would save at least a third of that, AudioAuditor shows both estimates and asks whether to **skip the slower checks** or **scan with everything**. Skipping only applies to that scan. Skipped columns stay blank, saved settings stay as they are, and **Refresh** runs those checks later. **Don't ask me about this again** turns the question off, and you can turn it back on in Settings > Analysis > Scan speed.
- A new **How long scans take** topic in the in-app Guide ranks every check. The Guide also gains topics for the visualizer and the spectrogram views.
- All of this works in the Linux beta too.

### Windows app

<details>
<summary>Setup, guide and player</summary>

- A skippable first-run setup lets you pick scan and privacy options, including the optional measurements. Fast checks start selected on new installs, and existing preferences are left alone. After an update you see a short list of what's new. Replay the guide and the optional tour from Settings > About. Both update screens have clearer layouts and wording.
- The built-in guide (toolbar or Settings > About) explains every verdict, check and measurement, plus shortcuts, privacy, Offline Mode and troubleshooting. It has search, follows your theme, and opens at the main window's height and about 70% of its width. Settings no longer have a help button beside each option.
- Smooth transitions: buttons fade on hover, windows fade in and out, Now Playing fades in and out of the library, Settings categories fade as you switch, and changing theme crossfades. Turn it off in Settings > Performance > Motion. It also turns off with Reduce motion, Battery Saver or software rendering.
- Now Playing settings are in one **Player controls** menu with four tabs: Playback, Lyrics, Look and Layout. Each tab is a single page that scrolls from top to bottom, the equalizer fits on it, and the search looks through every tab. Queue, shuffle, repeat and lyrics controls sit beside the transport buttons, and only one small popup opens at a time. The info row only shows whole items, and the rest become a "+N" marker listed on hover.
- **Spatial Audio** is now a proper headphone crossfeed. It only shares the low end between the ears, so treble is untouched, nothing is clipped below full scale, and switching it on or off fades instead of clicking. Choose Light, Medium or Strong in Settings > Playback & Audio.
- The equalizer sliders on Windows were upside down: dragging one up lowered that band. Now up is louder and down is quieter. Your saved equalizer sounds the same as before. Each band also shows its value from the start, and the preset box no longer says Flat when your settings aren't flat.
- The lyrics source and translation languages you pick are remembered, and so is the VU Meter visualizer, which used to turn back into Bars after a restart. A slow translation or lyrics search no longer lands on the next song.
- Karaoke keeps word spacing and punctuation, including letter-timed lyrics. Inactive lyrics and translations blur before the first line and after rewinding.
- Options under Crossfade and Spatial Audio fade out while their checkbox is off. Dropdown highlights are readable on light themes.
- F6 and Shift+F6 move between the main areas, arrow keys work on the focused control, and every player seek bar works from the keyboard.
- Mini Player volume and mute stay in step with the main and Now Playing controls and are remembered. Its artwork loads in the background, so big covers don't stall the controls.
- Supported FLAC and mono or stereo Opus tracks start sooner, and track changes reuse the Windows output device, including during rapid skipping.
- Nothing draws what you can't see. The small spectrogram isn't generated while Now Playing or a minimized window covers it, and the main visualizer only runs while it's on screen. During a scan it redraws about 30 times a second instead of 60. The glow around the album cover and the Color Drift background are lighter too. How much this saves depends on your graphics hardware.

</details>

<details>
<summary>Library, reports and shortcuts</summary>

- Each folder header shows real, fake, unknown and corrupted counts, plus MQA, TrueHD, Atmos, optimized and pending counts when there are any. Scrolling sideways no longer shifts rows up and down.
- The main toolbar keeps file commands, the status filter and search on one row. **More** holds folder grouping, issue filters and whatever doesn't fit, and selections survive opening it. Refresh is in there by default, and Settings can show its toolbar button.
- Search covers albums and status names. Issue filters find clipping, AI findings, incomplete checks and unavailable report audio. Copy Path and Copy File Name include every selected row.
- Turn off **Group by Folder** for a flat library view, which suits very large libraries. Selection, sorting, filters and playback carry over.
- Files with equal values keep their load order when you click a column header, in both directions, and a sorted column stays sorted when a scan ends.
- Reopen saved reports (AudioAuditor CSV, text, Excel, PDF and Word, plus CLI JSON and JSONL) with Add Files, drag and drop or Open With. They stay viewable when the original audio is missing. Older reports restore what they contain and say what couldn't be recovered. The Export menu adds **Open Saved Reports...** and **Saved Report History...**, which lists recently opened reports even after the file has moved.
- Exports (everything, the filtered view or selected rows) run in the background, so playback and scanning keep going. You can cancel, and a cancelled or failed export leaves the existing report alone.
- **Paste Metadata...**, **Convert Format...** and **Clean Up Tags...** are in the file right-click menu, and you can give them shortcuts in the Windows and Linux builds. **Settings > Keyboard Shortcuts** can assign, clear and reset shortcuts for file actions and warns about conflicts. Defaults include Ctrl+E for metadata editing, Ctrl+Shift+M for the metadata workspace, Ctrl+Shift+V to view a spectrogram and Ctrl+Shift+S to save spectrograms. Shift+F10 or the Menu key opens the context menu for the selected rows, and underlined letters work in submenus.
- **Copy Diagnostic Information** in Settings > About copies version, Windows, rendering, decoder and local detector status, without credentials, file paths or track metadata.
- **Refresh Details** lists files that failed, timed out or were unavailable, and their previous results stay. You can cancel Refresh and keep what finished.
- Large imports find files in the background with progress, check for duplicates by hash, skip folder loops, and report folders they can't read while carrying on with the rest.
- With an issue filter selected, the file list no longer rebuilds on every arriving result, which used to freeze the window briefly.
- The Wrapped date picker is readable, and Reset All Shortcuts asks once before restoring defaults.

</details>

### Spectrograms

<details>
<summary>Levels, large viewer, comparing and saving</summary>

- Levels are true dBFS. A full-scale sine reads 0 dBFS at any FFT size and with any window, so one loud click no longer darkens the whole image and two recordings can be compared directly. The default range is -130 to 0 dBFS and you can change it.
- The new default Kaiser window gives a cleaner floor above lossy cutoffs. Blackman-Harris and Hann are still in Settings and the large viewer.
- Standard mode overlaps its analysis windows instead of sampling one per column, so short events show up. High-Fidelity mode covers the whole recording including the end and keeps short events and narrow tones. Long renders show a real percentage, and a 60-minute High-Fidelity render went from about 19.5 seconds to 6.4 seconds with 8 threads.
- The large viewer is redesigned. It opens fitted to the window, keeps Hz, time and level axes in view while you zoom and pan, shows time, frequency and level under the cursor, and can be resized or maximized. A live playhead follows the current track, stays visible while paused, and clicking the spectrogram seeks there, even after zooming, panning, showing the end or opening a CUE track.
- **100%** shows one image pixel per screen pixel and keeps your place. Ctrl+wheel zooms and the plain wheel pans. **Auto** fits the level range to the loudest part of the recording, and **Reset** goes back to -130 to 0 dBFS.
- View Left or Right on their own, set the level floor and ceiling, and show 16, 19 and 20 kHz lines at any scale. Inferno, Viridis and Grayscale are new color choices. You can switch High-Fidelity from the viewer.
- The viewer and exported images draw the frequency the scan measured as a labelled line: "Detected cutoff" when the spectrum falls off a wall, "Highest content" when it doesn't. The Cutoff button turns it off.
- The small spectrogram has an Expand button (or double-click) that opens the large viewer with your current channel, scale and end view. A new Look menu changes colors and the analysis window, shared with Settings. Zoom past 1x and the visible part is redrawn sharply shortly after you stop scrolling.
- Exported images follow the viewer's settings and gain a time axis and round frequency labels. Saving several spectrograms to one folder no longer overwrites: repeated names get _2, _3 and so on.
- Individual CUE tracks work. Selecting one used to give an error. Now it shows only that track, with its time axis starting at 0:00.
- The Compare window's difference view is a dB map: black where the files match, red where A is louder, blue where B is louder. It states the shared range both files were trimmed to, such as "Common range: 0.00-182.40 s, 20-22,050 Hz". Fit shrinks both spectrograms to the window instead of cropping them, in Windows and the Linux beta.
- MP3 and MP2 files can now get spectrograms on Linux and macOS.

</details>

### Loudness range, album checks and duplicates

- **Loudness Range (LRA)** is measured with LUFS following EBU Tech 3342. It shows how much the loudness moves across a track, in LU. **PLR** (true peak minus integrated loudness) shows how much headroom a master kept. Both are optional columns under **Settings > Analysis > Columns & Features**. In the CLI use `--columns lra,plr`. They also appear in `scan --json` (`loudnessRange` with `hasLoudnessRange`, and `peakToLoudness`, which is null when either measurement is missing) and in every export. Files analyzed by an earlier version show "-" until you refresh them.
- **Album checks.** A folder that holds one album is checked for mixed sample rates or bit depths, lossless and lossy files mixed together, FAKE tracks among genuine ones, missing or repeated track numbers on each disc, and tracks tagged with another album. The folder header shows how many issues were found and the tooltip lists them. The CLI prints them under the scan summary. Folders of unrelated singles are left alone.
- **Match by Audio** in the duplicate finder compares Chromaprint fingerprints, so the same recording is found across formats, bitrates and different tags. Every duplicate group lists the best copy first with **★ Keep** and the reason, and says why each other copy ranks lower. The quality verdict counts first, so a genuine MP3 ranks above a FLAC marked FAKE. CLI: `duplicates --by audio`. On Linux and macOS install fpcalc (Chromaprint) from your package manager. Windows downloads it unless Offline Mode is on. A damaged CUE image no longer stops the search. That track is skipped.

### Formats and file checks

<details>
<summary>New formats</summary>

- **TrueHD and MLP** can be scanned, played, shown in spectrograms and reports, and converted, with Atmos metadata and presentation selection. Raw streams work without FFmpeg, and TrueHD inside a container uses the optional extended-format tools. A file that couldn't be fully recovered stays marked and can't replace converted output or delete the source.
- **Dolby Digital Plus (E-AC-3):** `.eac3` and `.ec3` files are recognized, and the optional extended-format tools show channel layouts and Atmos signaling. Only part of the stream is checked, and seeing no Atmos signal doesn't prove there is none in the rest of the file.
- **xHE-AAC and other AAC profiles.** MP4-family files (`.m4a`, `.mp4`, `.m4b`, `.m4r`, `.3gp`, `.3g2`) are read for their AAC profile. When it isn't plain AAC-LC, the Format column and the CLI name it, for example `.m4a (xHE-AAC)` or `.m4a (HE-AAC v2)`. Recognized profiles are AAC Main, SSR, LTP, HE-AAC, HE-AAC v2, AAC-LD, AAC-ELD and xHE-AAC. Windows 11 22H2 or newer decodes every xHE-AAC feature. The FFmpeg from the optional extended formats only partly decodes xHE-AAC, and some streams (such as those using MPEG Surround 212) fail. A file that is only partly decoded gets no quality verdict ("xHE-AAC was only partly decoded on this system; quality results are withheld."). The support diagnostics report has a new "xHE-AAC decoding" line.
- **IAMF / Eclipsa Audio:** `.iamf` files and IAMF tracks in MP4 show their layout (channel layouts, ambisonics order and scalable layers) and mix presentations in the Surround / Immersive column. With the optional extended formats they play and are analyzed from the base layer, without immersive rendering, like Dolby Atmos. Raw `.iamf` files have no duration, so they play but can't be seeked.
- **MPEG-H 3D Audio and Sony 360 Reality Audio:** MP4 files with MPEG-H audio (`mhm1` and `mha1`) and `.mhas` files are identified with their reference layout, such as "MPEG-H 3D Audio 22.2 reference layout". A file is only labelled 360 Reality Audio when its own tags say so. There is no MPEG-H decoder, so these files can't be played or analyzed and show "can be identified but not decoded (metadata only)".
- **OptimFROG:** `.ofr` and `.ofs` files are identified with sample rate, channels, bit depth and duration. To play or analyze them you need your own copy of the official OptimFROG decoder, because AudioAuditor doesn't ship it. Settings > Extended Formats has **Get OptimFROG...** (opens the official site, losslessaudio.org), **Select installed OptimFROG...** and **Find OptimFROG automatically**. Without a decoder the files show as metadata only.
- **More formats play.** With the optional extended formats installed, any file no built-in decoder can play (such as WavPack, Monkey's Audio/APE, TAK, DTS and IAMF) plays through FFmpeg with seeking. Multichannel audio is downmixed to stereo. 51 file extensions are accepted in total. The extended formats setup installs FFmpeg packages checked against pinned versions built from signed official release source, and existing installs keep working.
- **Matroska (MKA and WebM).** The extension never said what audio was inside. AudioAuditor now reads the codec out of the container and judges the file as that codec, so FLAC in an MKA is judged as lossless, and the Format column reads `.mka (FLAC)`. A lossy source passed off as lossless inside Matroska is caught like anywhere else. There's a new **Container Codec** export column. When the container gives no bitrate, it comes from the size of the selected audio track itself, so cover art and other tracks don't change it. Matroska tags are read, written and stripped at the right level (collection, album or track, including nested entries).
- **True Audio (`.tta`)** is now treated as lossless. It used to be judged against the MP3 lowpass curve.
- **Add Files** lists every supported format. The old filter was a dozen formats behind, so `.mka`, `.webm`, `.tak`, `.mp2`, `.m4b`, `.ac3` and others only loaded by drag and drop or folder scan.

</details>

<details>
<summary>Quality details and extra checks</summary>

- **Quality details.** Windows status tooltips, **View Quality Details...**, CLI details and JSON, reports and the optional analysis tags now show the rule behind a verdict, the measurements, the limits and what to do next.
- **Resolution column.** It shows how much of a 20-, 24- or 32-bit lossless file actually carries audio. 16-bit audio padded into a 24-bit file reads "16 of 24 bits used", and a file where only a fade or edit touches the extra bits reads "~16 of 24 bits used". Lossless files above 48 kHz also show whether the spectrum stops at a wall between 20 and 27.5 kHz, which points to upsampling from 44.1 or 48 kHz. The source rate is only named when a steep wall sits at 22.05 kHz. This is evidence, not proof: dither, gain changes and processing fill the low bits of 16-bit material, noise shaping adds ultrasonic noise, and a band-limited recording looks like an upsample. Each tooltip states the limits that apply. If the decoder doesn't deliver bit-exact samples, the bit-depth reading is inconclusive.
- The check is on by default (**Settings > Analysis > Resolution**), and 16-bit and lossy files cost nothing extra. The bit-depth part never changes a verdict. The hi-res upsampling part can, unless you turn off **Flag likely hi-res upsampling as FAKE** (see above). Results appear in exports, text reports, analysis tags (`AUDIOAUDITOR_RESOLUTION`), CLI `info` and CLI JSON (`resolution` and `resolutionSummary`). Turning the check on or off means cached files are analyzed again once.
- **HDCD.** An optional **HDCD** column finds HDCD-encoded audio in 16-bit, 44.1 kHz stereo lossless files and shows whether peak extend is used, the largest gain adjustment, whether the transient filter is used, and any code errors. It needs the optional extended-format tools and decodes each eligible file once more, so it's off by default (**Settings > Analysis > HDCD**). Detection never changes a verdict. Results appear in exports, analysis tags (`AUDIOAUDITOR_HDCD`), CLI output and CLI JSON (`hdcd` and `hdcdSummary`). To restore an HDCD disc's extended dynamic range, tick **Decode HDCD (writes 24-bit)** in the Batch Editor's Convert tab, or run `convert --decode-hdcd`. WAV, AIFF and FLAC output is written as 24-bit. Files without HDCD gain nothing from decoding.
- **8D audio.** An optional **8D** column and setting (Settings > Analysis > Columns & Features) detects the "8D audio" effect common on YouTube, where the left/right balance sweeps in a steady circle for most of the song. It reports the rotation period, for example "8D (10.0 s rotation)", "Possible 8D" or "No", and "Not checked" for mono, silent or sub-30-second files. It's off by default. Results show in exports (an **8D** column) and the text report, and can be written to tags as `AUDIOAUDITOR_8D`.
- **Reported and detected BPM.** The BPM in your tags stays separate from an independent estimate, and you can see when the two disagree or the estimate is unsure. Detected BPM can be wrong, for example by doubling a slow tempo or halving a fast one, and it is never written to your tags by itself. Detection is optional and uses more CPU.
- **Deep integrity verification** (optional) checks FLAC frame CRCs, sequence, sample count and the stored audio MD5, the structure of supported PCM and float WAVE and RF64 files, or runs a strict FFmpeg decode of all audio streams. Verifying selected files, or the CLI's `--integrity`, shows confirmed damage, incomplete checks, missing tools and errors, and never changes the file.
- **Audio defects** (optional) finds suspected clicks and pops, dropouts, stuck samples, exact short repeated blocks and abrupt cuts, with timestamps and the affected channel. It doesn't change the verdict, and intentional sounds and edits can look like defects.
- **Deep transcode check (MDCT frame alignment).** The normal fake-lossless test looks at where a file's spectrum stops, which catches nearly all lowpassed sources. But an encoder run with its lowpass off leaves content all the way up, so there's no edge to measure. This check looks for the holes a lossy codec leaves behind, which show up when the audio is re-analyzed at the right sample alignment. In testing, genuine CD rips scored 1.00 to 1.09, while the same tracks round-tripped through ffmpeg's AAC encoder at 320 kbps scored 2.16 to 2.79, and every other check read those as genuine. It adds about a second per file and only runs on lossless files that already passed the cutoff check, so it's off by default (**Settings > Analysis > Deep Transcode Check**). It doesn't detect Opus or MP3 sources, Apple-encoded AAC, or audio resampled after decoding, and Vorbis is hard to classify. It can never mark a file FAKE on its own. It can only drop a verdict to UNKNOWN for a closer look, and a clean result doesn't prove the file is genuine. The reading shows in the **MDCT Alignment Ratio** and **MDCT Transform Match** export columns, in `info` as `MDCT Alignment`, and in CLI JSON as `mdctPeakRatio`, `mdctHypothesis` and `mdctBestOffset`.
- Standard 5.1 WAV loudness now works through the normal analysis path. Definitive 32-bit integer bit-depth readings need bit-exact samples, and float-rounded input reads as inconclusive. Experimental spectral checks now handle six-channel PCM WAV files.

</details>

### AI detection

<details>
<summary>COSMIC, evidence reports and other providers</summary>

- **COSMIC** ([cosmic.audio](https://cosmic.audio/)) is a new AI music detection service that listens to a whole recording with a trained model. Add your own COSMIC API key in **Settings > Analysis > AI Detection**, and scans can include a COSMIC check next to AudioAuditor's own detectors. In the CLI use `--cosmic`, which reads the key from `COSMIC_API_KEY` or the one saved in the app. It is off by default. It uploads the whole file, so scans ask you to confirm first unless you've turned that prompt off. COSMIC deletes the audio when the check ends, and its Privacy Policy has the details. Checks use your COSMIC plan or credits. The recording must be between 20 seconds and 10 minutes, and up to 90 MiB for lossless audio or 25 MiB for other formats. Shorter recordings are reported as not judged, not as clean. Unsupported extensions and over-limit files are skipped on your PC.
- AI results are estimates. COSMIC can make a file **Likely** or **Possible**, never **Confirmed**, and nothing found doesn't prove a person made the music.
- A one-time introduction to COSMIC links to its website and settings. Dismiss it for good, or reopen it from **Settings > Analysis > About COSMIC**.
- **AI evidence reports.** Every detector now records what it is, what it found, how confident it was, which parts of the track it checked, and whether it ran locally or online. See it in the grid tooltip, the new **View AI Evidence...** dialog, all export formats, CLI JSON and the analysis tags. The AI column names the evidence, such as a verified C2PA claim, an AudioSeal or PerTh watermark, an OpenAI SynthID result, a statistical model result or a metadata indicator. Unsupported, unavailable, timed-out and partly finished checks look different from a clean result. Failed online checks aren't reused from the cache, so a later scan can retry.
- **C2PA Content Credentials** are checked offline with the bundled official c2patool 0.27.15, which validates signatures, trust and file bindings instead of looking for marker text. A generative claim only counts when both the signature and the signer's trust check out. A broken binding shows as a red integrity warning, not an AI match. WAV, MP3, M4A, MP4, M4B, M4R and 3GP are checked.
- **Local watermark detectors.** An optional, separately downloaded CPU-only pack uses Meta AudioSeal 0.2.0 and Resemble AI PerTh 1.0.1 from hash-pinned, audited inputs, and the app refuses a pack that has been changed. The local PerTh score is for information only and never counts toward the AI result, because it was trained on speech and flags real music. **Fast** mode runs metadata and C2PA checks without loading models, **Standard** samples three regions, and **Thorough** checks up to twelve and adds WavMark decoding. **View AI Evidence...** shows per detector where a mark was found, where it looked and found nothing, and where it never looked. Each local check has a 120-second limit. Ordinary quality results appear while local AI checks keep running, with pending ones marked in the grid, and metadata edits, renames, moves and destructive conversions wait until local AI finishes.
- **Analyze / Identify > AI Detection Capabilities...** lists the local detectors and online verification services with their status.
- **OpenAI SynthID verification.** **Analyze / Identify > Verify with OpenAI...** checks a file after you confirm the upload. Batch verification is off by default and needs you to acknowledge the privacy terms. Your account must have access to OpenAI's content-provenance endpoint, and saving a key doesn't confirm that. Files up to 60 seconds and 50 MiB are sent whole, and longer or unsupported files send at most three 20-second, 16 kHz mono excerpts, deleted afterwards. OpenAI provenance checks aren't eligible for zero retention.
- **Resemble verification.** Audio goes straight to Resemble with your own key. The consent screen explains the combined Detect and Watermark charges, and every request asks for zero retention.
- Keys are stored encrypted, never in `options.txt`. Each service needs its own upload approval, so approving OpenAI doesn't cover Resemble, and Offline Mode blocks all of it. There's no local decoder for Google's audio SynthID, so Settings links to Google's SynthID information and ElevenLabs' detector resources instead.
- In the CLI, `--openai` and `--resemble` allow uploads for that run only, use your personal credentials, and have to be repeated when you resume. Both checks may be billed, and cancelling may not stop the provider's processing or charges. They never become saved defaults. Refresh never uploads files again.
- The public AI audio detection guide explains each method, its privacy limits, and when a result can name a service versus only a watermark family.

</details>

### CLI

<details>
<summary>Scan output, search, reports and commands</summary>

- Scan results are grouped under a header for each folder, like the desktop app, showing the folder name (for example Example Band), its file count and its real, fake, unknown and corrupted counts. Each file gets one compact row with status, format, bitrate, cutoff and flags, fitted to your terminal width. `--verbose` keeps the detailed view. Large scans list only flagged and failed files, and files that couldn't be analyzed show the reason. JSON output is unchanged.
- Every measurement you turn on (`--lufs`, `--true-peak`, `--dynamic-range`, `--bpm`, `--defects`, `--integrity`, `--rip-log`) gets its own labelled column. `--columns` picks the columns yourself, and with `export` it picks the report's columns and their order. `--filter` uses the interactive search terms (`--filter clip`, `--filter "is:ai ext:mp3"`) and `--sort name|cutoff|bitrate|status` orders each folder. Both also work with `export` and `report`.
- `--fail-on fake,corrupt` (or `clip`, `ai`, `flagged`) makes `scan`, `export` and `report` exit with `3` when any scanned file matches, even files hidden by `--status` or `--filter`.
- `--strict` on `analyze` and `export` returns `2` when input discovery was incomplete or an analysis failed. Completed results are still there, and verdicts alone never fail the command. Usage errors return `1` and cancelling returns `130`.
- When output goes to a file or another program, progress goes to standard error, so `scan > results.txt` holds only results.
- In interactive mode, type `search` (or `/`) for a search bar that filters your last scan or report as you type. Use the arrow keys to choose a file and Enter for its details. `search <words>` lists matches directly, with filters such as `status:fake`, `folder:<name>`, `ext:flac`, `is:ai`, `is:clip` and `is:error`. `results` shows the last listing again, `open <number|name>` shows one file's details, and `export -o <file>` saves the last results without rescanning.
- The up and down arrows recall earlier commands, including from past sessions, and Tab completes command names and paths. Commands that contain keys, tokens or secrets are never saved. `history` shows the saved list and `history clear` deletes it.
- Reopen saved reports with `report` or `export --from-report`, without rescanning. `analyze --jsonl` streams finished results and ends with a summary. `--checkpoint` starts a new journal and `--resume` continues it.
- `convert` and `replaygain` preview with `--dry-run` and apply with `--yes`, with JSON results available. Conversion keeps originals and won't let an output overwrite an input. ReplayGain makes backups by default.
- New commands cover metadata cleanup, text imports, master/folder transfers, batch numbering and artwork changes, selected analysis-tag writes, granular stripping, and exporting embedded covers. You can also copy and move files, save playlists, compare waveforms or paired spectrograms, manage favorites, read date-filtered Wrapped statistics, and build music-service and sheet-music links.
- `stats`, `favorites` and `compare` print readable summaries, and `--json` still gives machine output. `metadata <file>` shows that file's tags, a mistyped metadata action is named in the error, and `favorites add` refuses a file that doesn't exist.
- `rename` reads only the tags it needs unless `--quick` asks for analysis. Previewing 198 files went from about 36 seconds to about 1 second with identical results. `metadata write-analysis` analyzes several files at once, and matching a folder of tags to another (Paste Metadata and `metadata transfer`) takes about half the time on large folders. `--json` writes results as it goes instead of building the whole report in memory first.
- `mdct-scan` measures the deep transcode check's raw ratio for every file in a folder and reports the median, minimum and maximum, so you can compare known-genuine tracks with deliberate transcodes. `--hole-factor <n>` sets how sensitive the hole test is. `--ai-selfcheck` runs checks of the AI scoring rules and the detector pack's responses.
- `analyze` accepts `--hdcd` and `--no-hdcd`, `--resolution` and `--no-resolution`, and `--8d` and `--no-8d`. `--fast` turns all three off. The scan output's Format line shows the codec profile, and `info` prints "Codec Profile:" and "Surround:" lines and an 8D section. CLI JSON gains `codecProfile`, `surround`, `spatialMotion` and `spatialMotionSummary`.
- `path add` makes a downloaded CLI available as `audioauditor` in new PowerShell, Command Prompt and terminal windows, without admin rights. `path remove` undoes it and `path status` shows which copy runs. The installer already does this.
- A mistyped command suggests the closest one (`Did you mean 'scan'?`), and help screens list `scan`, `info`, `export` and `report` first. Bad options and unsupported combinations are rejected before any work starts. Metadata strip and cover removal reject `--dry-run` instead of changing files anyway. Piping in more than 50,000 paths gives an error instead of silently cutting the list.
- The CLI follows the shared Offline Mode setting. Colors work in classic Command Prompt and PowerShell windows, where raw codes like `[0m` used to show as text.

</details>

<details>
<summary>Spectrograms from the CLI</summary>

- Choose what `spectrogram` renders: all of a folder, a `--limit`, a repeatable `--random` pick, `--scanned` or `--unscanned` files, a `--status` such as fake, the files in a saved report with `--from-report`, or each track of a CUE sheet. Preview any selection with `--dry-run`.
- `--layout flat`, `mirror` or `beside` picks where images go, and `--name` templates such as `"{status}/{artist}/{name}"` sort them into folders.
- Set the look with `--hifi`, `--channel`, `--end`, `--window`, `--colormap`, `--floor` and `--ceiling`.
- Images have the same title, axes, dB legend and cutoff lines as desktop exports, so they come out larger than the `--width` and `--height` plot size. `--raw` gives the bare plot at exactly that size. `--cutoff` scans files without saved results so the line always appears.
- You now see why a file failed instead of "too short or silent". The command exits with 1 when nothing could be saved, and with 2 under `--strict` when anything failed. Ctrl+C keeps the images already saved and exits with 130.
- Render in parallel with `--threads`, `--cpu` and `--memory`.

</details>

### Linux desktop beta

- The [v3.0.0 source archive](https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.0/AudioAuditor-3.0.0-Source.zip) includes the Linux desktop app and build instructions.
- The Linux desktop app comes for x64 and ARM64 as an AppImage, a .deb package or a .tar.xz archive, with the same analysis engine as Windows. It's a beta and has had less testing than the Windows app. A macOS desktop build is not released.
- Settings now has the same sections, labels and descriptions as Windows. Online AI checks, including COSMIC, and the custom theme builder are on Settings pages instead of separate windows.
- New in Settings: **Smooth transitions**, CPU and memory presets scaled to your computer, a confirmation before switching Offline Mode, and the same restore-session behavior as Windows (turning it on also turns on the scan cache).
- COSMIC reminds you when it's on but has no API key, at most every few hours. Its confirmation before a scan matches Windows, with a **Don't ask before each scan** option.
- View Album Cover opens the cover in its own window with **Save Cover...**, and right-clicking the cover beside the spectrogram saves it too.
- The beta switches to the Winter theme for the season, with the same banner to keep it or switch back. The choice is shared with Windows so you're only asked once, and a theme you pick yourself is never changed back.
- Windows with a title bar open at the same size as on Windows. They used to open larger by the title bar's height and the borders' width.
- Folder summaries in a grouped library update when files change instead of on every redraw, and the visualizer does no unused work while paused or in Scope mode.
- Opening files while AudioAuditor is running but not responding shows a message instead of dropping the files.
- Files decoded by FFmpeg (AAC/M4A, ALAC, WMA, APE, WavPack, TAK and others) are read straight from its output instead of a temporary file. A file FFmpeg can't finish decoding cleanly falls back to the old method.

### Measured performance improvements

| Measured task | Before → after | Time reduction |
| --- | ---: | ---: |
| Opening a 50,000-file scan cache | 2,290 → 510 ms | **78% less time** |
| Opening a 50,000-file scan cache, updating one file and saving | 4,900 → 1,050 ms | **79% less time** |
| Opening Settings for the first time | 7,495 → 609 ms | **92% less time** |
| Saving settings (middle result of 100 saves) | 2,064 → 355 ms | **83% less time** |
| Finding 10,000 files for an import | 8,669.8 → 1,000.2 ms | **88% less time** |
| Adding 100,000 test results to the list, grouped by folder | 213.63 → 63.44 seconds | **70% less time** |
| Adding 300,000 test results, flat list instead of grouped | 145.28 → 17.10 seconds | **88% less time** |
| Finishing a 100,000-file scan after the last result | 2.85 → 1.00 seconds | **65% less time** |
| Seeing quality results with local AI checks on | 5.53 → 0.66 seconds | **88% less waiting** |
| Drawing a standard spectrogram of a 30-second WAV | 344 → 261 ms | **24% less time** |

These numbers come from testing single parts of the app on one computer. They don't mean every scan is that much faster, and they aren't a comparison of v2.0 against the final v3.0. The import and grid tests leave out audio decoding. The Settings result is the first opening with the detector pack installed, and opening it again didn't get faster. The AI result used three 20-second stereo WAVs, and the final AI results arrived at about the same time as before. Your hardware, files and enabled checks change what you'll see.

Also measured:

- The audio defects check is about 1.5 to 2 times faster with the same findings, and whole scans with it on took 8 to 15% less time.
- On Linux and macOS, single-pass analysis was about 5% faster. With loudness, true peak, dynamic range and BPM on, 21 files decoded by FFmpeg analyzed about twice as fast and needed no temporary disk space instead of 550 MB, with identical results.
- The new scan cache trades some speed for others: saving a whole new library at once takes longer (about 4.2 s instead of 1.8 s for 50,000 files), and a scan with nothing to reanalyze reads its 50,000 entries in about 2 s.

### Fixes

<details>
<summary>Everything fixed in v3.0.0</summary>

**Playback and the player**

- The first song after launch no longer starts muted. The short fade-in waited on a timer that ran late right after launch, so the opening of the first song played silently. It now follows the audio and always lasts 150 ms from the first note.
- The Windows app keeps your volume when you restart it. It used to go back to 100% every launch.
- Seeking through FLAC no longer stops on a false frame match, and seeking keeps the play or pause state.
- An audio-output error near the end of a recording no longer moves the queue on as if playback finished. The status bar tells you how to retry.
- The Windows media Stop button stops playback. Turning off background cycling in Now Playing stays off after playback resumes.
- Crossfade follows the loop setting: with Loop off, playback stops after the last song, and Loop One repeats the song. Every song fades into the next, where every second one used to end without a fade.
- A file that failed to open for playback is released right away, so you can rename or delete it.
- Track changes cancel old normalization scans so an older result can't bring back its gain. Normalization measures the peak of the whole track instead of the first 30 seconds, so a loud passage later in a song can't clip.
- The Queue window no longer goes stale while open.
- Multi-file CUE sheets use the right audio file and track boundaries in playback, scans, exports and spectrograms.
- Wrapped and Statistics no longer count paused time as listening time. A damaged statistics file is kept aside and a fresh one started, instead of statistics silently not saving.

**Windows interface**

- Settings search shows the name and page of each result again. The rows were blank.
- The **OFFLINE** badge is readable on dark themes, and the duplicate finder and waveform comparison windows show their dividing lines again.
- Right-click actions apply to the row you clicked while keeping a multiple selection. Long menus scroll within the screen.
- Spectrogram channel, frequency-scale and end-range buttons work and switch from the visualizer when needed. A previous file's spectrogram no longer reappears after **Clear All** or over a corrupt file's "Cannot generate" message.
- Changing options or closing a spectrogram window cancels the old render, so stale images and labels don't show. Previews, viewers, comparisons and PNG labels use the rendered audio's sample rate and settings, and the color legend matches the selected palette. Short files and silence render normally, and valid MP3 tails no longer fail on a wrong duration estimate. Comparison controls work, and image differences recalculate when you move the alignment sliders.
- Spectrogram saves run off the main window. An existing image is only replaced after a full write, and your audio file can't be picked as the destination.
- Font changes fit the toolbar, and a bad font file leaves your working font alone.
- The file list no longer jumps when you turn on a column such as HDCD.
- Settings and the main window no longer run off small or highly scaled screens. Every Settings tab scrolls.
- Clicking a link, including the COSMIC privacy link, no longer shows a recovery notice or crashes. If a browser can't open from AI settings, you get an error instead.
- Settings copied to a new PC or a fresh Windows install are recognized as an existing setup, so the first start shows what's new instead of new-user setup.
- Opening files with AudioAuditor while it's already running reaches a window that is still starting, busy or minimized to the tray, and shows a message if the running copy doesn't respond.
- Scan rows no longer stop updating after an error in the window, only one Edit Cache session can be open at a time, and checking sources for an imported report no longer blocks the main window.
- The time-left estimate during a scan is steadier on fast and mostly cached scans. Crash logs keep web addresses intact, and only file paths are hidden.

**Scanning and analysis**

- FLAC aliases and standard Opus are decoded without using huge amounts of memory. A file too big to handle reports an error.
- FLAC files with damaged frames are still analyzed. The damaged stretch counts as silence and the rest is measured. Deep integrity verification still reports the damage, and playback still stops at it.
- Every MKA file reported UNKNOWN, because a zero bitrate stopped the verdict however cleanly the audio decoded. The bitrate now comes from the selected audio track's size, which also fixes `.webm` and any container with the same gap. A Matroska file whose codec has no Media Foundation decoder now gets the same "install ffmpeg" guidance as other formats, instead of "Cannot decode audio data", which read like a damaged file.
- Refresh's time limit didn't stop the analysis. After 120 seconds Refresh moved on but the work kept running and timed-out rows weren't counted. It's now cancelled at the limit and counted.
- Clearing or closing cancels import preparation as well as analysis. Cancelled folder walks, playlist expansion and archive extraction can't refill a cleared list, their temporary files are removed, and Clear All clears the saved session folders.
- Recursive scans carry on past folders they can't read and avoid junction loops. Per-file analysis timeouts stop the real work in both the app and the CLI.

**Tags, conversion and files**

- **A failed conversion could delete the file it was meant to replace.** With Overwrite on, ffmpeg wrote straight over the destination, and on failure the half-written file was deleted, taking the good one with it. Conversions now write to a temporary file that replaces the destination only on success.
- **Cancelling a conversion left ffmpeg running.** Closing the Batch Editor mid-conversion stopped waiting but didn't stop ffmpeg, which kept writing files. Cancelling now ends it and removes its partial output.
- Converting with **Delete original** keeps the original whenever FFmpeg hits a decoding error, so a damaged source is never replaced by a broken copy. It also keeps the original when the new file would lack tags or cover art, and lists what's missing.
- Converting from Ogg Vorbis or Opus, and converting to AIFF, now carries the tags over.
- DSD files converted to WAV, AIFF or FLAC are written as 24-bit instead of 16-bit, and a file that disappears during a batch conversion no longer stops the rest.
- Saving tags without changing the year no longer shortens a full date such as 2024-05-17 to 2024.
- Copying files refuses to finish if the source changes during the copy, so a copy never mixes two versions. The source and any existing destination are left untouched.
- Exports check the destination against your source audio and archives, including results hidden by a filter and paths that differ only by case. Reports are replaced only after a successful write, and an unsupported inferred format is rejected.
- **Strip (feat. ...)** in Smart Rename only matches whole words, so "Left" and "Defeat" stay intact. Clean Up keeps titles with words like "Visit" or "Subscribe" unless they point to a website or channel.
- When one online tag source times out, **Auto-Tag (online)** carries on with the others.
- Settings and encrypted credentials save safely even with several copies of the app or CLI running, and a file that can't be read stops the save instead of being overwritten. An unreadable themes, EQ presets or Now Playing layouts file is no longer overwritten by the next save. A damaged one is kept beside the original with a `.bad-` name, and a briefly locked one is retried.
- Portable updates keep only the newest backup of the previous version.
- Libre.fm authorization opens Libre.fm instead of Last.fm.

**CLI**

- Exporting current results with an unknown `--status` is rejected instead of replacing the report with an empty one. Cancelling an export keeps finished analysis in the scan cache and leaves the existing report alone.
- Text from saved reports and rip logs can no longer send terminal control or text-direction characters to your terminal.
- `scan --json` and `checklog --json` exit with an error when the receiving program closes early, instead of reporting success with incomplete output.

</details>

### Under the hood

- The app, CLI and shared projects run on .NET 10, including the December 2026 security updates (.NET 10.0.16). Portable builds include their own runtime and the TrueHD decoder.
- The public tests (generated test files and Windows layout and state checks) are in the repository, along with CI checks for Windows and portable builds and contributor instructions.
- Component licenses and notices for the local detectors are in `Third.Party.Notices/`. The c2patool notice lists all 453 components from its official SBOM, and the optional detector pack lists its AudioSeal, PerTh, CPython, PyTorch, NumPy and runtime notices.
- Credits and the README now separate what ships with AudioAuditor, the optional AI detector pack, and tools you supply yourself. Settings and Credits include "Logo by ParsecFirefly."
- While the local detector pack runs, it can't download models, install packages or send telemetry.

<details>
<summary>Earlier releases</summary>

## v2.0.0

### New Features
- **Settings search** — a search box in the Settings header jumps straight to any setting by name, switching tabs and scrolling/highlighting the match, so you no longer have to hunt through all 7 tabs.
- **Sheet music lookup** — right-click a file (or several) → **Analyze / Identify → "Find Sheet Music..."**, or the new button on the Now Playing bar, searches IMSLP's public-domain/classical catalog for real matches with real download links, stepping through multi-selections one at a time with Prev/Next. Anything outside IMSLP's catalog (most modern/pop songs) falls back to a one-click web search.
- **ColorMatch scope controls** — Now Playing and Main Window ColorMatch can each be restricted to just **Backgrounds**, **Buttons & icons**, and/or **Text** (Settings → Appearance → "ColorMatch Scope"), instead of recoloring everything. The Queue and Settings windows also got their own independent ColorMatch toggle instead of always following the Main Window's.
- **Custom fonts** — pick from a built-in font list or add your own `.ttf`/`.otf` file (Settings → Appearance → "App Font"); the chosen font applies across the whole app and custom files are copied into `%APPDATA%\AudioAuditor\Fonts\` so they survive the original file being moved or deleted.
- **CD Rip Checker (replaces the old "Rip Quality" detector)** — the previous signal-based rip check (which guessed at rip integrity from the waveform) is gone; reading the actual **CD ripping log** is the right way to verify a rip. AudioAuditor now scores EAC / XLD / whipper logs with the OPS deduction model via the optional [cambia](https://github.com/arg274/cambia) checker, showing the 0–100 score and every deduction. Three ways to use it: a dedicated **Tools → Check CD Rip Log…** window (drop a `.log` or browse), the `checklog` / `riplog` CLI command, and an opt-in scan-time **Rip Log** column that auto-detects the log sitting next to your files (one cambia run per folder). The old `--rip-quality` flag and "Rip Quality" column/setting are removed.
- **Batch Editor Overhaul - Many more options and bundled some previous settings into the same one while still keeping some of the older simple editor style window(s) for individual audio files. 
  - **Manual Edit** — set any tag field (Title, Artist, Album, Album Artist, Year, Genre, Composer, Comment, Disc) across the whole selection at once. Only the fields you check are written; everything else is left untouched. Includes track-number tools (set all to one number, or auto-number in list order) and full batch **album-cover** control: pick one image for all, fetch covers online per album, or strip covers from all. Also has a one-click **"Fill missing fields online"** that searches the metadata providers and auto-applies high-confidence matches to *empty fields only*, leaving everything you've already set untouched.
  - **Auto-Tag BETA** — auto-searches MusicBrainz / iTunes / AcoustID + Cover Art Archive on open, pre-selects high-confidence matches, and adds a one-click **"Apply High-Confidence"** button so a folder of files can be tagged in a single action (still fully reviewable before writing). Auto-tagging now also parses messy/untagged filenames (junk-stripped, "Artist - Title" split) so files with little or no existing metadata match far more reliably.
    - **More sources** — added **Deezer** and **TheAudioDB** (no key needed, on by default; great for covers and soundtrack coverage), plus optional **Discogs** and **fanart.tv** that activate once you enter a token/key (remembered between sessions; environment variables `DISCOGS_TOKEN` / `FANARTTV_API_KEY` are also honored). When the best match is missing a cover, genre, or composer, one is borrowed from another source's result.
    - **Soundtracks, OSTs & scores** — the matcher now detects soundtrack context (from the album/folder name or a "Various Artists" artist), prefers soundtrack-typed releases, fills the **Composer** field, sets **Album Artist** to "Various Artists" for compilations, and gives soundtrack candidates a scoring nudge so an OST wins over a same-titled pop single.
    - **Live results** — files now report **success/failure as each one finishes** (with the matched source), instead of the grid sitting empty until the whole batch is done. Results and cover thumbnails stream into the list progressively, the status bar shows a running matched/unmatched tally, and a **"⚠ unmatched"** button lists exactly which files couldn't be matched and why. Searching also runs several files in parallel (respecting each provider's rate limit) so large batches finish faster.
    - **Cover preview** — proposed cover art is shown as a thumbnail in the changes list so you can vet artwork before it's written.
    - **Streaming link → Comment** — optionally look the track up on a streaming service and embed its URL in the Comment field (and, for MP3s, an ID3v2 `WXXX` URL frame). Pick the platform per run: **Deezer** and **Apple Music** work with no setup; **Spotify** activates once you enter a Client ID + Secret, and **YouTube** with a Data API key (all remembered between sessions; env vars `SPOTIFY_CLIENT_ID`/`SPOTIFY_CLIENT_SECRET`/`YOUTUBE_API_KEY` honored). The link is appended without clobbering an existing comment. CLI: `--streaming-link <deezer|apple|spotify|youtube>` with `--spotify-id`/`--spotify-secret`/`--youtube-key`.
  - **Rename** — exposes the custom-pattern engine with more tokens (`{albumartist}`, `{track3}`, `{disc}`, `{genre}`), case modifiers (`{title:upper|lower|title}`), configurable track zero-padding, a find/replace box, and **inline-editable** proposed names. Now also has whole-name **transforms** that apply in both manual and smart modes: a case dropdown (as-is / lower / UPPER / Title), a spaces dropdown (keep / underscores / spaces), and a **Strip "(feat. …)"** toggle — all remembered between sessions and reflected live in the preview.
  - **Convert** — a new **Convert** tab converts the selected files between formats (MP3, FLAC, WAV, AAC/M4A, OGG Vorbis, Opus, WMA, AIFF) using **FFmpeg** — placed next to the app or installed on your PATH — carrying tags and embedded cover art over (`-map_metadata 0`) where the target supports them. Per-codec quality/bitrate controls, a choice of output folder (or in-place), overwrite and "delete originals" options, and a live preview of the resulting filenames. FFmpeg is run as a separate process alongside AudioAuditor, if no FFmpeg is found the tab shows a notice and everything else keeps working.
  - **Clean Up** — strips download, source, and sponsor junk out of free-text tag fields: "downloaded from …", "ripped using …", bare website names, and promo stuff in the Comment and Title fields. Modest by design — only the matched span is removed rather than the whole field, a Title is never emptied, and a field containing no junk is left completely alone. Can also wipe the Comment field outright instead. Every change is previewed first.
  - **Paste metadata** — a new **"Paste metadata…"** dialog (Manual Edit tab) takes a pasted blob and figures out what goes where. It auto-detects three shapes: a **tracklist** (numbered or `Artist - Title` lines, fuzzy-matched to your files by title/track), a **CSV/table** (one row per file, matched by a filename column or row order), and a **single "Field: value" block** (applied to every file). You can also **copy from a master file** — pull the album/album-artist/year/genre/disc/composer (and optionally the cover art) from one well-tagged file onto the rest. Every proposed change is shown in a reviewable, per-row checkable grid before anything is written.
- **Transfer metadata between sets of files** — copy all the tags (and cover art) from one folder of files onto another, even when the two folders are in different formats. Point it at a source folder whose files are well-tagged (say, a lower-quality rip with great metadata) and it auto-matches each of your loaded files to its counterpart by title/filename (extension-agnostic, fuzzy, with positional fallback when the counts line up), then copies only the fields you tick onto the better-quality copies. Perfect for moving metadata onto pristine but untagged files. Reachable from the grid right-click → **"Transfer metadata from another folder…"**, or via Paste metadata → **From another folder**; every change is reviewable before it's written, with optional per-file backups.
- **Write analysis to files** — bake what AudioAuditor measured back into the audio files themselves. A new grid right-click → **"Write Analysis to Files…"** dialog lets you pick any analyzed fields — LUFS, True Peak, Dynamic Range, the **real/measured bitrate**, sample rate, bit depth, MQA, AI verdict, fake-stereo, clipping, rip log, BPM, ReplayGain, and more — and writes each as a dedicated custom tag (ID3v2 `TXXX` for MP3, Vorbis comments for FLAC/OGG/Opus, `----` atoms for M4A/ALAC) plus a single human-readable `AudioAuditor:` summary line in the Comment field. Re-running replaces the summary instead of stacking it, your existing comment is preserved, and per-file backups are optional. (The measured bitrate is written as a tag/note — the *stated* bitrate lives in the audio header and can't be changed without re-encoding.)
- **"Wrapped" export** — the Wrapped stats dashboard can now be exported as a shareable **PNG**, **JPEG**, or one-page **PDF** (rendered with a solid background so it's never transparent/black), using a built-in dependency-free PDF writer.
- **Footer scan bar** — scanning now shows a compact progress bar with a live **ETA** read-out centered in the status footer, alongside a **pause/resume** button, so you can watch (and pause) a scan without it shoving the rest of the footer around.

- **CLI `credits` command** — `AudioAuditorCLI credits` (also available in interactive mode) prints the same open-source library/author/license/link info as the GUI's Credits window.
- **CLI `enrich` — live results & more sources** — the metadata enrich command now prints a per-file ✓/~/✗ line as each file finishes (with the matched source) instead of going quiet until the end, and lists any unmatched files at the end. New flags `--deezer`, `--theaudiodb`, `--discogs-token <t>`, and `--fanarttv-key <k>` (env vars `DISCOGS_TOKEN` / `FANARTTV_API_KEY` honored) enable the same extra sources and soundtrack handling as the GUI — the scanner engine is shared, so results match.
- **Color picker magnifier** — while the eyedropper is active and you hover over the album cover, a small color circle follows your cursor showing the exact color you're about to pick, making it much easier to land on the right shade. The magnifier now sits closer to the cursor and is a touch smaller for finer aiming.
- **CLI `selfcheck` command** — runs the built-in assertion suite against the build you actually have, covering the tag-comment merge, the junk detector, file renaming, and the AI scoring rules. Handy for confirming a portable download isn't corrupt.

### Improvements
- **ColorMatch colors are now saved per album cover** — picking or confirming a color scheme on one track automatically applies it to every track that has the *exact same* embedded cover, so whole albums theme consistently instead of needing the colors re-picked per file. Singles with their own cover stay independent, and any colors you'd already saved per-file migrate over automatically the first time you play the track.

#### AI detection — rebuilt scoring
- **Confidence now reflects evidence strength instead of marker count.** The detector always computed a strength-weighted score, but it was being discarded and re-derived from *how many* markers turned up. That inverted the whole hierarchy: one definitive **AudioSeal / SynthID / Suno** marker scored 65% and displayed as merely "Possible", while two vague generic phrases scored 100% and displayed as "Yes". A single verifiable marker now reads "Yes" on its own, and vague ones rank below it.
- **Detectors no longer cancel each other out.** Results used to be averaged, so a confirmed watermark sitting next to a barely-triggered spectral flag scored *lower* than the watermark alone. Independent evidence now reinforces instead of diluting — adding a signal can only raise the score.
- **Each detector counts for what it can actually prove** — a watermark or C2PA marker at full weight, the SH Labs model high, the spectral heuristics at half. The practical consequence: **the experimental spectral checks can no longer produce a confident "Yes" on their own**, only "Possible".
- **The AI column names its evidence** — `Yes - watermark (86%)` or `Possible - heuristic (52%)` instead of a bare percentage, so a heuristic guess never looks like proof. The same detail reaches the tooltip, the CLI, and the JSON output.
- **A confident "human" verdict from SH Labs now clears a spectral flag.** Its probability was previously only consulted when it happened to be incriminating, so the model could accuse a file but never exonerate one. It still never overrides an embedded watermark.
- **AI markers are found in the middle of files.** The raw-byte scan only ever read the first and last 64KB, so any marker written into the body of a file was invisible. It now covers 128KB at the start, 128KB at the end, and four 64KB slices spread through the body.
- **Heavily limited human masters are no longer flagged on their own.** The two obfuscation checks (hard limiting, crest-factor homogeneity) could satisfy the "two flags means suspicious" rule between themselves — and aggressive limiting is completely normal on loudness-war masters.
- **The AI tally in the status bar** counted only watermark hits, so it under-reported against the verdicts actually shown in the grid.

#### AI detection — a new spectral check, and a wider watermark scan

- **A new check looks for the one artifact that usually gets left behind.** The existing spectral checks all ask variations of "does this sound over-processed", which heavily-mastered human records also answer yes to. The new one asks something different: are there evenly spaced narrow ridges in the spectrum? That pattern comes from the upsampling layers inside the model itself — it's the audio equivalent of the checkerboard artifact in AI images — so it's tied to how the track was built rather than to how it was mixed. It also survives MP3 and AAC, unlike the ultrasonic check, which the encoder's lowpass usually erases.
  - Measured against a small labeled set (each lossless file also tested as a 320 kbps MP3 so the format couldn't be doing the separating): it fired on all three AI tracks and none of the human ones, and each transcode scored within 0.02 of its original.
  - **What this does not do yet:** a single check can't reach a verdict on its own — that rule is deliberate and unchanged — so a file where only this one fires still shows "No". The evidence now appears in the tooltip, the CLI, and the JSON output instead of being invisible. Turning it into a verdict on its own needs a much larger labeled set than six files, and that hasn't been done.
- **The spectral checks now look at the whole track instead of the first 30 seconds.** They read three ten-second regions from across the track, and — more importantly — each check now spreads its measurements over that whole span. Previously every check took its samples consecutively from the very beginning, which for most of them meant roughly the first three seconds. So checks asking "how much does this track vary" were answering about the intro and generalising to the song, and a sparse or slow-building opening read as machine-uniform. Measured effect: human tracks now score visibly further from AI ones than they did before, because real music varies across a track while a generator artifact stays put.
- **UTF-16 AI markers are detected now , for real this time.** An older version did do this, but the scan only ever decoded ASCII, so markers written in UTF-16 (common in ID3v2 frames and C2PA blobs) were invisible no matter how explicit they were. The scan now catches them regardless of encoding or byte alignment.
- **Six more generators recognised** — Riffusion, MusicGen, ElevenLabs Music, Mureka, CassetteAI, and Sonauto, plus `udio.ai`. Suno's model marker is matched by prefix rather than by listing `chirp-v2`, `v3`, `v4` one at a time, so new Suno models are covered the day they ship instead of whenever the list gets updated.
- **Google's Lyria is matched only in its qualified forms** ("Google Lyria", "DeepMind Lyria", `lyria-002`). Plain "lyria" is a perfectly plausible artist or track name, and a match there counts as evidence — one missed detection is a far better trade than wrongly accusing someone's song, which is the reason it was designed this way.
- **Spectral findings are kept even when they fall short of a verdict.** The checks' results were being computed and then thrown away unless they crossed the "suspicious" line, so a check that fired without corroboration left no trace anywhere. They're now recorded either way, and the AI column's tooltip names the specific checks that fired instead of showing only "Heuristic — spectral (52%)". This changes what you can see, not what the app concludes.

### Fixes
- **The automatic updater now fails if the SHA files do not match the offical source.** Update files must come from this project's official GitHub releases, downloads are size-limited, and SHA-256 sidecar files are parsed strictly. A missing or mismatched hash blocks installation instead of offering an unsafe "install anyway" option, and temporary updater files are isolated and cleaned up (NOTE: that there is a slight potential for this to misfire so if it alerts for you, please dont automatically think that the download has been compromised, I'm just trying to make this software safer for you guys :) ).
- **Custom service links can no longer launch arbitrary Windows protocols.** User-configured search links are restricted to absolute HTTP/HTTPS URLs. Maloja connections require HTTPS, with plain HTTP allowed only for a server running on the local machine.
- **Archive and playlist imports are hardened against malicious files.** Archive extraction now blocks path traversal and symbolic links, limits entry counts and extracted sizes, and removes partial extraction directories after rejection. Large or excessively long playlists are rejected before they can exhaust memory or processing time.
- **Unprotected Scrobbling API credentials are no longer left in plaintext settings.** Existing plaintext credential entries are migrated into the encrypted Windows credential file without overwriting newer encrypted values, credential saves are atomic, and plaintext entries are removed only after encrypted storage succeeds, this was not an issue for every key but was for some newer ones.
- **Single-instance file forwarding now rejects malformed IPC messages.** Invalid, oddly sized, or oversized payloads are discarded before unmanaged memory is read.
- **Improved detection of 320 kbps MP3-to-lossless transcodes with measurable spectral cutoffs.** Take a 320 kbps MP3, convert it to FLAC, WAV, or AIFF, and AudioAuditor had mistakenly called it lossless. Two separate things had to be fixed. The verdict accepted any file whose content reached roughly 19.8 kHz — but LAME at 320 kbps stops at about 20.5 kHz, so the transcode sat comfortably inside the tolerance and passed. Underneath that, the cutoff scan usually never found the edge at all: it set its search threshold relative to the file's own midrange, so on any track with a quiet top end it looked thousands of Hz below the real edge, correctly rejected the wrong answer it had found, and then reported "full bandwidth" instead. Both are fixed — the scan now looks for the edge directly, and the verdict weighs **how steeply** the spectrum stops rather than only where. A mastering engineer's gentle rolloff and an encoder's brick wall land at similar frequencies but look nothing alike, and that difference is what the check now reads. Nothing that passed before can fail without a genuine wall being measured.
- **File details and exports now show "Cutoff Drop"** — the measured steepness of that spectral edge, in dB. This is the evidence behind a fake-lossless verdict, so it sits next to the verdict instead of staying buried in the analyzer. A blank or small value means the file simply ends gradually, which is normal.
- **Worth knowing:** this catches lowpassed sources, which is nearly all of them, but it is not magic. An encoder deliberately run with its lowpass disabled leaves content all the way to the top and no cutoff-based check — this one included — can tell that apart from real lossless. That needs a different kind of analysis entirely.
- **Wide-stereo tracks can't be falsely detected any more.** The spectrum was measured by folding the channels down to a mono mix first, and mixing cancels anything the two channels hold out of phase. On a track with wide stereo effects that could carve a gap into the spectrum that exists in neither channel on its own — and a gap near the top is exactly what now reads as a lossy source. Each channel is measured separately now, so a frequency counts as present if *any* channel has it.
- **DSD files (.dsf/.dff) now decode properly.** Much of the old decoder for this was wrong. The DSF header was read at the wrong offsets, so the sample rate was picked up from a field that is always zero. Both file types were unpacked as though each channel's data sat in one contiguous run, when DSF actually alternates fixed-size blocks between channels and DFF alternates single bytes — so stereo came out as noise. Anything above DSD64 was labelled with half its real rate, putting every frequency reading an octave out. And the conversion to PCM used no filtering, so the huge amount of ultrasonic noise that DSD deliberately parks above the audible range folded straight back down into the music. All four are fixed, and files are now decoded a piece at a time instead of being loaded into memory whole — a DSD128 track used to need gigabytes of RAM.
- **Mono Opus files are no longer reported as fake stereo.** The Opus reader assumed every file was stereo instead of reading the channel count from the file, so a mono track was decoded into two identical channels and then flagged "Mono Duplicate" by the fake-stereo detector — a problem the reader had created itself.
- **Correctly encoded MP2, AC-3, AMR and Speex files are no longer called fake.** The cutoff-versus-bitrate curves describe *encoders*, but they were being picked by *file extension*, and anything unrecognized fell back to LAME's MP3 curve. Those formats genuinely roll off lower than MP3 does at the same bitrate, so honest files failed a test meant for a different codec — a normal 192 kbps MP2 was reported as fake. Formats without a curve of their own now report "unknown" rather than accusing the file.
- **Audiobook and ringtone files are judged consistently.** `.m4b` and `.m4r` hold ordinary AAC, the same as `.m4a`, but they weren't recognized as AAC and were measured against the MP3 curve instead — so identical audio could get a different verdict depending only on the file's extension. `.mp4`, `.3gp`, `.3g2` and `.webm` were mismatched the same way.
- **Dynamic Range now agrees with other DR meters.** The measurement picked the 20% of the track with the widest gap between peak and average — which finds the quietest, most dynamic passages, like intros and fades. The established method uses the *loudest* 20%. Scores were coming out several points higher than foobar2000 or the standard DR meter would report for the same file.
- **Batch Editor scrollbars are now themed** — the scrollbars on the Rename tab, the Auto-Tag changes grid, the Manual Edit panel, and the "⚠ unmatched" failures popup now use the app's themed slider instead of the default Windows scrollbar, matching the rest of the window in both light and dark themes.
- **Batch Editor now matches the app theme** — every control in the Batch Editor (checkboxes, radio buttons, text boxes, dropdowns, tabs, buttons, and the changes/rename grids) is now fully themed, so nothing falls back to default Windows styling and no text blends into the background. Fixed several controls that referenced missing theme colors (invisible borders / wrong row colors) and verified readability across light and dark themes.
- **Open-source credits/licenses now work in the portable build** — the bundled license texts are embedded directly in the exe instead of shipping as loose files beside it, so "View license" in Settings → About → Open Source no longer fails on the portable build (it previously only worked in the installed version).
- **Tag clean-up no longer rewrites files that had no junk in them.** Any comment or title ending in punctuation ("Great song.") was reported as changed and written back, because trailing punctuation was being stripped even when no junk pattern had matched anything.
- **Tag clean-up no longer destroys dot-separated titles.** The bare-domain matcher treated ordinary English words as top-level domains, so `Song.To.Sample` was cleaned down to `Sample` and `Artist.Title.Live` was emptied entirely.
- **Transferring metadata between folders no longer applies bad matches.** When the two folders held different numbers of files, a barely-similar match was applied anyway and an unrelated file's tags were written over your own. Files without a close enough match are now left untouched and reported in the summary.
- **Writing analysis to files no longer adds foreign tag containers.** It created every tag type each format could hold, so MP3s came back with an APE tag attached and FLACs with both ID3v2 and APE — precisely the cruft the Metadata Strip tool exists to remove. Values now go into the tags a file already carries.
- **Renaming can change letter case again.** Every rename path in the app treated a case-only change as "nothing to do", so the Rename tab's case transform (lower / UPPER / Title) silently did nothing on Windows. All rename paths now share one implementation.
- **The Convert tab explains itself when FFmpeg is missing** — a link to a suitable build, the exact folder to drop the binary into, and a Re-check button, instead of a dead warning line that required restarting the app after installing it.
- **Batch edits reject a non-numeric year, disc, or track number** instead of quietly writing 0 and wiping that field across every selected file.
- **Covers fetched per album no longer collide** — grouping ignored the artist, so two different artists' "Greatest Hits" ended up sharing one piece of artwork.
- **Out-of-phase files record their stereo correlation.** Negative values were being skipped, which is exactly the case worth writing down.
- **Interactive CLI help lists `checklog` and `config`**, both of which already worked but were missing from the command list.

### Other
- **Supporters list** — added Jung and Pistachio to Settings → About → Supporters. (Support this project here through Github Sponsers or Ko-Fi, both attached in the repo, to get your name listed!)
- **Scan cache file is now smaller on disk** — cache entries no longer write empty strings or empty lists to JSON; fields that are not set for a given file are omitted entirely, reducing cache file size significantly for typical libraries.
- **Fewer settings that only had one sensible answer** — nine options were removed and the good behavior made unconditional. **Battery Saver** loses its "Entire program" checkbox and its five per-area checkboxes: turning it on now stops every ambient animation, with a single **Keep the audio visualizer running** option to spare the visualizer (the one exemption I think was actually used lol). If you were running per-area mode with the visualizer deliberately left animating, that choice is carried over automatically. **Cache album art colors** and **Persist color cache to disk** are gone — the color cache is always on and always saved, since turning it off only meant re-extracting the same palettes on every track change and every launch. **Use region-aware store URLs** is gone too; the separate **Store region** dropdown was always the real control, and switching it off just sent you to the wrong storefront. Existing settings files are read as-is, so nothing else is disturbed. Dont worry about these few settings being removed they wont effect anything and now that some of them are set to always on. It should be a large improvement for those who never went through the massive settings list to turn them on (I dont blame you guys, its pretty long lol), and they also are set to use very little storage in the kb to at most a few mb even for a large collection of info.
- **Scan cache is rebuilt once on first launch** — the AI scoring change and the fake-lossless fix both mean entries cached by an older version would carry stale results: the old AI confidence values, and lossless verdicts made before the spectral-edge check existed. They are recomputed rather than trusted.
- **Version identification** is now read from the assembly instead of four hardcoded strings that had drifted between 1.5 and 1.8.0.
- **The AI detection DSP now has regression tests** — the spectral maths had none, so thresholds could drift with nothing to catch it. There is now a test file covering the new grid-peak check (including the case most likely to produce false positives: an MP3's brick-wall lowpass, which must not be mistaken for a generator artifact) and the watermark scan's encoding handling. A separate, skipped-by-default harness prints raw measurements per file for re-tuning thresholds against your own labeled samples.
- **Removed dead code** — four superseded windows (the old standalone Now Playing window, Batch Metadata, Batch Rename, and the online/offline dialog) plus assorted unreferenced helpers were deleted; all of their functionality had already moved into the Batch Editor and the embedded Now Playing panel.

## v1.8.0

### New Features

#### Scrobbling — Multi-Service Support
- **Libre.fm support** — scrobble to Libre.fm, the free and open-source Last.fm alternative. Authenticate with your Libre.fm credentials in Settings → Integrations.
- **ListenBrainz support** — scrobble to ListenBrainz, the open-source music listening tracker by MetaBrainz. Enter your user token in Settings → Integrations.
- **Maloja support (self-hosted)** — scrobble to your own [Maloja](https://github.com/krateng/maloja) server via its ListenBrainz-compatible submit endpoint. Enter your server URL and API key in Settings → Integrations; the API key is stored encrypted (DPAPI) like the other credentials, and your Maloja profile shows up in the ♫ widget's Profiles menu alongside the others.
- **All four services run together** — Last.fm, Libre.fm, ListenBrainz, and Maloja all scrobble simultaneously. Each can be enabled/authenticated independently in Settings → Integrations, and a single playthrough fans out to every active service.
- **Configurable scrobble thresholds** — replaces the previous hardcoded "50% OR 240s" rule. Set `Scrobble at percent`, `Scrobble at seconds`, and `Minimum track length` in Settings → Integrations; the first rule met fires the scrobble. Set a value to `0` to disable that rule.
- **Anti-duplicate by max position reached** — seeking past the threshold and back never re-triggers a scrobble within the same play; the manager tracks the furthest position the song has reached, not the current position.
- **Pause All Scrobbling toggle** — global on/off from Settings → Integrations or the new corner widget popup. While paused, no service receives now-playing or scrobble events.
- **Per-song blacklist** — "Never Scrobble This Song" from the corner widget adds the current artist + title to a blacklist (persisted in `options.txt`). Matching is **cross-library by Artist|Title**, so duplicate copies of the same song in different folders all stay un-scrobbled.
- **Don't Scrobble Current Song** — one-time skip for the current play without blacklisting; useful for previewing a track you don't want to count.
- **Scrobble Now** — manually push the current track's scrobble immediately, regardless of threshold.
- **Corner status widget** — new bottom-right ♫ icon in the main window status bar (replacing the old "Last.fm: Not Connected" text indicator), with a label to its left showing "Scrobbling" / "Paused" / "Offline" / "Not connected". Click to open the scrobble menu: dynamic per-service profile links, one-click Scrobble Now / Don't Scrobble / Never Scrobble This Song, and the global pause toggle. The widget uses rounded, subtle accent hover states and muted opacity when paused or offline.

#### Now Playing — Background Animations
- **Stars** — independent per-star twinkle phase, gentle parallax drift, a wider size/brightness spread, and rare soft-bloom bright stars.
- **Shooting Stars** — sporadic streak scheduler: occasional meteors with a tapered glowing tail, a bright bloom head, randomized entry edge/angle, and a clean fade-out.
- **Color Drift** — a slow, smooth ambient color gradient that shifts with the album palette.
- **Rain** — angled wind-blown streaks with varied length/opacity/speed and an optional **lightning** flash (tasteful double-flicker, off-able, frequency configurable).
- **Snow** — soft drifting flakes with per-flake sinusoidal sway and a configurable size/large-flake mix.
- **Leaves** — autumn leaves tumbling and swaying on the wind (shares the Snow density control).
- **Underwater** — a calm deep-sea scene: slowly rising bubbles, drifting blue/teal light shafts, swaying seaweed, and the occasional fish silhouette.
- **Configurable, theme-matched controls** — Settings → Appearance → Now Playing Visuals exposes a mode picker (Off / Color Drift / Stars / Shooting Stars / Rain / Snow / Leaves / Underwater), two sliders per effect plus the lightning toggle, and a global animation-speed slider. All sliders tint to the active theme and live-apply.
- **Auto-cycling** — optionally cycle through background modes automatically, including switching on each song change, at a configurable speed.

#### Mini Player
- **Floating mini player** — a compact, draggable, always-on-top window (toolbar **Mini Player** button) with cover art, title/artist, transport, seek, volume/mute, and shuffle. It has its own optional inline visualizer that runs independently of the main window, and the window grows/shrinks as you toggle it. Always-on-top preference is remembered.

#### Now Playing — ColorMatch Eyedropper
- New **eyedropper icon** in the Now Playing player bar (inside the **Color options** flyout, next to the ColorMatch toggle). Click to enter picker mode, then click anywhere on the album cover to sample that pixel's color. Choose how many colors to pick — **3 to 6** per track (default 3) — with the picker-count stepper in the Color options flyout.
- **Picked colors override the auto-extracted album palette** — the background gradient, bottom bar tint, title highlight, buttons, icons, seek bar, volume bar, labels, active toggles, and visualizer colors all immediately switch to the picks. The first three picks drive the palette (icons, glow, visualizer); any extra picks enrich the background gradient as additional stops.
- **Clean picker flow** — the picker stays active until you've made the chosen number of picks, then closes and clears the cover cursor/hover state. Click the eyedropper again to start a fresh session.
- **Right-click the eyedropper to reset** and revert to auto-extracted colors.
- **Per-track state** — overrides stay session-only unless the disk color cache option is enabled, in which case picked colors are saved using hashed cache keys. The chosen pick count persists in `options.txt`. Visualizer colors are clamped to a minimum luminance so dark picks still glow.

#### Equalizer — Profiles
- **Built-in EQ presets**: Flat, Bass Boost, Vocal, Rock, Pop, Jazz, Classical, Electronic — pick from a new dropdown in the EQ panel and the bands jump to the preset shape with the new gains applied to the current track immediately.
- **Save current as a custom profile** — "Save..." button next to the dropdown prompts for a name, snapshots the current 10-band gains, and persists them to `%APPDATA%/AudioAuditor/eq-profiles.json`. Custom profiles appear at the bottom of the dropdown after a separator.
- **Delete a custom profile** — when a custom profile is selected, a Delete button appears alongside Save. Built-in profiles cannot be deleted or overwritten.
- **Auto-detect current shape** — opening the EQ panel auto-selects the matching profile if the saved gains exactly match a built-in or custom one, otherwise leaves the dropdown on Flat.

#### Batch Metadata Editor
- **Multi-file tag enrichment (GUI)** — select files in the grid and open **Batch Metadata** to fetch missing tags from online providers (MusicBrainz and others). Choose which fields (title, artist, album, album-artist, year, track/disc, genre, composer, lyrics, cover art…) and providers to use, **preview every proposed change** in a grid, then apply. "Missing-only" by default so existing tags aren't clobbered.

#### Custom Themes
- **Build your own theme** — a theme editor in Settings → Appearance: name it, set the palette, and watch a live preview update as you drag the controls. Saved custom themes persist and appear alongside the built-ins in the theme picker, and can be re-edited or deleted (built-ins can't).

#### Your Wrapped
- **AudioAuditor Wrapped** — a big, single stats dashboard of your local listening and library stats (files scanned, hours listened, top artists/albums/tracks, favorite formats, library quality, and more). Stats are gathered 100% locally from your plays/scans/analyses, and can be reset anytime.

#### Session Restore & Crash Recovery
- **Reload your last session** — AudioAuditor remembers which files/folders you had loaded and offers to restore them on the next launch.
- **Crash recovery** — if the app exits abnormally it leaves a recovery marker and offers to bring back your previous session (plus a crash snapshot) the next time you open it.

#### Visual Customization
- **Main-window background image** — set a custom image behind the main window, with adjustable blur and opacity.
- **Now Playing backdrop** — use the album art, a custom image, or custom colors as the Now Playing background, with blur, brightness, zoom, and position controls.
- **Cover shape** — choose the album-cover shape in Now Playing and the Mini Player.
- **Playbar styles** — pick a playbar animation style, applied across the main window, Now Playing, and the Mini Player.

#### Now Playing — Layout Profiles
- **Single-row player bar** — the bottom player bar keeps transport controls, auto-play, secondary tools, volume, and Back in one row, with long song/artist text trimmed before controls can overlap.
- **Visualizer-aware layout profiles** — Now Playing saves separate layout profiles for windowed/fullscreen with the visualizer on or off, including user-adjusted sizes, offsets, visualizer height, and visualizer placement in the user settings file.
- **Standalone bottom-bar alignment** — artist text in the standalone Now Playing bottom bar sits slightly lower so it lines up more naturally with the song title.

#### Now Playing — Customize Layout
- **Compact, collapsible menu** — the Customize Layout popup was far too long. It's now organized into collapsible sections (Layout Profiles, Bottom Bar Buttons, Glow Options, Backdrop, Sizes, Position Offsets), collapsed by default so you expand only what you need. Reset to Default stays pinned at the bottom.
- **No more runaway width** — expanding the "Bottom Bar Buttons" section used to stretch the popup absurdly wide (a big gap between each button label and its move arrows) because the panel had no width bound. It's now a fixed, compact width that wraps text and keeps the rows tight; height still scrolls within the popup.
- **Album Cover Glow slider** — new size slider in the Customize Layout popup. `0` removes the glow around the album cover entirely, `1` is the default soft halo, and values up to `2.0` make the glow noticeably larger. Setting persists to user settings (`NpCoverGlowSize`) so it survives restarts. The breathing-pulse animation respects the new scale.

#### Now Playing — Look Up This Song
- **Independent search services** — the Now Playing "look up this song" magnifier now has its **own** configurable service list, separate from the main window's search buttons. Set up to 6 services, pick which appear (uncheck "Show" to display fewer), and configure custom search URLs/icons — all in Settings → Appearance → "Now Playing — Look Up This Song".
- **Copy from main window** — one button seeds the Now Playing services from your existing main-window setup as a starting point. (New installs and existing configs are seeded automatically on first run, so nothing looks empty.)

#### Performance & Accessibility (Desktop)
- **Reduce motion** — the Settings → Appearance "Enable UI animations" toggle is now **"Reduce motion"**, and it's comprehensive: it stops Now Playing backgrounds, cover glow, lyric transitions, and playbar effects **and** the audio visualizer (both the main and mini-player visualizers, which previously kept animating). One switch to calm the whole app on lower-end hardware.
- **Battery Saver** — new Settings → Cache & Files → Performance mode that disables animations to save power. A master toggle plus per-area checkboxes (Now Playing backgrounds, audio visualizer, cover glow, lyric transitions, waveform & playbar effects) and an **"Entire program (all areas)"** option. Applies live, no restart; manual on/off.
- **Hardware acceleration control** — new render-mode selector (Auto / **Force software (CPU only)**) for machines with flaky GPU drivers, plus a read-out of the detected render tier. Applies on restart.
- **Lighter blurred backdrops** — the main-window and Now Playing album backdrops are now GPU-cached (BitmapCache), so their heavy blur isn't recomputed every animation frame while particles/gradients move over them.
- **Lighter oscilloscope visualizer** — the Scope visualizer style no longer allocates a fresh point buffer (~one per horizontal pixel) every frame; it reuses a single buffer and only rebuilds it when the window is resized, cutting steady 60fps GC churn on the Now Playing screen.

#### Main Window — Toolbar
- **Optional toolbar buttons** — new Settings → Appearance toggles let you hide the **Your Wrapped** button, the **Mini Player** button, and the **music-service** buttons from the main toolbar if you don't use them. All three are shown by default.

---

### Coming Soon
- A browser version of AudioAuditor is in development and should be available in the next few months.
- A **macOS CLI** is also coming soon.

---

### Improvements & Fixes

#### Now Playing — Color Options
- **"Color match" button is now "Color options"** — the Now Playing toolbar color button (and its flyout) is renamed to Color options, and the flyout now hosts a themed picker-count stepper alongside the existing Color Match toggle and eyedropper.

#### Playback — Loading & Gapless
- **No more "is it frozen?" on heavy files** — track loading (decoder open + duration scan) used to run on the UI thread, so a large FLAC, a VBR MP3 that needs a full duration scan, or a slow-to-parse container could freeze the window for a few seconds and look like a crash. Loading now happens on a background thread (serialized so rapid skips don't overlap), keeping the UI responsive while a track loads.
- **Earlier gapless pre-buffer** — the next track is now prepared a little earlier (when ~5s remain instead of 3s) so it's ready in time for a seamless switch even on slower files.

#### Settings — Window
- **Drag from anywhere** — the Settings window can now be moved by click-dragging any empty area of it, not just the title strip. Clicks on buttons, tabs, sliders, combo boxes, list items, and text fields still work normally, and the close button no longer starts a drag.

#### Settings — Credits & Licenses
- **New credits window** — credits all the open-source projects this app uses, with a **View license** button for each that opens its full license/notice text, shipped with the app in a `Third.Party.Notices` folder.

#### GUI — Lyrics
- **Lyric line-change animation no longer interrupts itself** — the catch-up retry was setting `_npCurrentLyricIndex = -1` and re-calling the highlighter on every tick, even when the first call already advanced the line successfully. That double-call cancelled the in-flight `DoubleAnimation`/`ColorAnimation` mid-transition. The retry now only re-runs when the first call hasn't advanced, so the smooth easing curve is preserved for line changes.
- **Blur-mode lyric blur returns after minimize/restore** — fixed: minimize → restore used to leave the Lyrics mode showing enabled but inactive lines visually un-blurred. `ResumeAnimations` and `UpdateLyricsWorkState` now explicitly re-apply blur effects on restore.
- **Provider fallback behavior** — Auto lyrics now keeps trying local, LRCLIB, and Netease before showing "none found," prefers timed lyrics over plain text when available, and applies the conservative censored-lyrics fallback only when the option is enabled.
- **Translated synced lyrics** — translation rebuilds preserve synced lyric timing and immediately re-run highlight/scroll against the current playback position.
- **Standalone Now Playing lyric sync** — the separate Now Playing window uses the same delayed catch-up behavior as the main Now Playing surface so synced lyrics start highlighting and scrolling after load.

#### GUI — Lyrics (Timing)
- **Tighter synced-lyric tracking** — the active lyric line was advanced only by the 50 ms Now Playing update timer, a `DispatcherTimer` that runs below rendering priority and could be delayed by heavy background animations — so the highlight sometimes lagged or desynced under load and was fine when idle. While timed lyrics play, the highlight is now also driven from the per-frame render loop at the live playback position (it early-returns when the line hasn't changed, so it stays cheap), and the decorative Color Drift gradient timer is throttled (imperceptibly) while lyrics track, freeing UI-thread time. Some lag inherent to the audio buffer remains (covered by the existing 200 ms look-ahead), but tracking is noticeably steadier.

#### Playback — Persistence
- **Volume actually remembers** — fixed: the bottom-right Now Playing volume slider had a hardcoded XAML default of `Value="80"` that overwrote the loaded value when the NP panel hadn't been shown yet. Removed; the slider now picks up the saved value cleanly on launch.

#### Playback — Up Next
- **Shuffle-aware Up Next** — fixed: when shuffle was on, the "Up Next" preview showed the current shuffled track, not the next one. It now reads `_shuffleDeckIndex + 1` and wraps to `_shuffleDeck[0]` when looping all.

#### Stability — Crash Logging
- **Full-coverage crash logging** — crash logging now captures WPF UI-thread exceptions (`DispatcherUnhandledException`) and unobserved background-task exceptions (`TaskScheduler.UnobservedTaskException`) in addition to `AppDomain.UnhandledException`. Previously a crash on the UI thread (e.g. opening certain files) left no log at all, making reports undiagnosable.
- **On by default, with an opt-out** — local crash logging is now enabled by default (it was opt-in). The first-run/upgrade Welcome dialog explains it and lets you turn it off, and the Settings toggle still works. Logs stay 100% local and have file paths redacted.

#### Stability — Multichannel / Dolby Atmos Playback
- **Verified multichannel-safe** — the playback DSP chain (Equalizer → Spatial Audio) and the file analyzer were confirmed against 5.1 / 7.1 / 7.1.4 audio (AAC, E-AC-3, ALAC): unsupported or undecodable tracks now fail gracefully (auto-skip with a status message, or a single error dialog) instead of taking the app down. Added an automated multichannel regression test so this can't quietly break again.

#### Settings — Persistence Reliability
- **Column layout saves on change, not just on exit** — column order and widths are now persisted (debounced) whenever you reorder or resize a column, instead of only when the app closes cleanly. A crash no longer wipes your grid layout.
- **Settings-save failures are no longer silent** — the options-file save/load and column-layout save paths previously swallowed every exception, so a failed write silently lost your settings with no trace. These now write a local crash log so the cause is visible.

#### Audio Analysis — ALAC
- **ALAC bit depth & bitrate now reported** — Apple Lossless files in `.m4a`/`.mp4` containers previously showed blank bit depth and bitrate because TagLib reports `0` for ALAC. AudioAuditor now parses the ALAC magic-cookie atom (`ALACSpecificConfig`) to read the real bit depth, sample rate, channel count, and average bitrate.

#### Audio Analysis — MQA
- **Fixed MQA false positives** — the embedded-MQA scanner flagged a file the moment it saw the 36-bit sync word **once**. Across 8 bit positions and ~132k samples that's a real (~1 in 65,000) chance of a random match in ordinary lossless files, so large libraries collected phantom "MQA" tags. Detection now requires the sync word to **recur at least 3 times** at the same bit position — which genuine MQA always does (the sync repeats every frame), while a chance collision does not. Backed by unit tests covering single/double/triple sync occurrences and random-noise input.

#### Packaging — Setup Installer
- **New Windows installer** — alongside the existing portable `.exe`, there's now a proper Inno Setup installer (`AudioAuditor-Setup-<version>.exe`) with Start Menu/desktop shortcuts, an uninstaller, optional file associations, and a choice of per-user or all-users install. Build both with `scripts\Build-Installer.ps1`; the winget package now uses the installer.

#### Under the Hood
- **Codebase split for maintainability** — many large source files were broken into focused partials (Now Playing, ThemeManager, Settings, MainWindow, the analyzer) with no behavior change, making the app easier to evolve safely.
- **Automated test suites** — new Core and Windows test projects now guard the analyzer settings, color pipeline, lyric matching/timing, shuffle, smart-rename, theme persistence, multichannel DSP, and MQA detection against regressions.

## v1.7.0

### This is gonna be a long one lol
### New Features

#### GUI — Spectrogram Tools
- **High-Fidelity spectrogram (16384 FFT, Blackman-Harris window)** — produces sharper frequency detail at the cost of longer render time. Recommended for lossy artifact inspection. Toggle in Settings → Export
- **Scientific color theme (Magma perceptual gradient)** — replaces the default heatmap with a perceptually uniform dark-purple to yellow gradient. Toggle in Settings → Export
- **Compare Spectrograms** — side-by-side full-resolution spectrogram view with **Overlay** (adjustable blend slider) and **Wipe** (draggable vertical splitter) comparison modes
- **View Spectrogram** — right-click any file to open a fullscreen spectrogram window with zoom, pan, and channel controls (mono / L / R / stereo)
- Spectrogram viewer and compare window use the custom window chrome (rounded corners, draggable title bar, themed close button)
- Spectrograms are cached in memory (up to 30 LRU entries) — re-opening a previously viewed spectrogram loads instantly

#### GUI — Offline Mode
- New **Offline Mode** toggle in Settings → Integrations that disables all network calls: lyrics fetching, update checks, SH Labs AI detection, Last.fm scrobbling, lyric translation, Discord Rich Presence
- First-launch dialog asks Online or Offline — Online is highlighted as recommended and pre-selected
- Confirmation popup shown when switching modes in either direction
- `● OFFLINE` badge in the status bar while Offline Mode is active

#### GUI — Crossfade
- More crossfade options: Equal Power, Linear, Natural, and Sequential (no overlap)
- Crossfade duration range expanded from 10 seconds to **15 seconds**
- Default crossfade duration for new installs changed from 3 seconds to **5 seconds** (existing user settings are preserved)
- New **"Crossfade on manual skip"** toggle (Settings → Playback): when disabled, crossfade only triggers at natural song-end auto-advance, not when you press Next/Previous
- **"Crossfade on manual skip"** defaults to **OFF** for new installs

#### GUI — Favorites System
- **Star any file** to mark it as a favorite via the star column or right-click menu
- Favorites always sort to the top and persist in `%APPDATA%\AudioAuditor\favorites.json`
- **Move Up / Move Down** in the right-click Favorites submenu to reorder starred files
- Clear All Favorites and Edit Favorites File buttons in Settings → Cache & Files
- Star column is reorderable and can be hidden via the Column Visibility panel

#### GUI — Lyrics Save & Auto-Save
- **Save Lyrics as .lrc** button in the Now Playing control bar — one-click export of fetched timed lyrics
- Right-click any lyric line → "Save Lyrics as .lrc"
- **Auto-save fetched lyrics** (Settings → Playback): silently writes a `.lrc` file next to the track when timed lyrics are fetched online, skipping files that already have one; off by default

#### GUI — Performance Presets
- **CPU presets now scale to your hardware** — Low (25%), Medium (50%), High (75%), and Maximum (100%) dynamically use percentages of your logical processor count instead of fixed thread counts
- **Memory presets now scale to your RAM** — High (25% RAM), Very High (50% RAM), and Maximum (75% RAM) dynamically calculate limits based on your total system memory
- Fixed preset labels now display the actual calculated thread count / MB in parentheses

#### GUI — Now Playing Color Cache
- **Cache album art colors** (Settings → Cache & Files → Now Playing Colors) is **on by default** — extracted album-art colors are kept in memory while the app is open so skipping tracks and scrolling through Now Playing with **Color Match** enabled is noticeably smoother. Cache is cleared when the program closes
- **Persist color cache to disk** sub-option (off by default) keeps a tiny amount of color data (a few bytes of RGB per cached track, hashed keys — no file paths) in `%APPDATA%\AudioAuditor\` so the smoothness survives app restarts

#### Scan Stability / Performance
- Fixed GUI and CLI scans that could appear stuck or stop progressing during large analysis runs.
- Analysis now avoids nested blocking worker tasks and batches GUI progress updates to keep scans moving.
- Settings toggles now stay in sync with the DataGrid and the analyzer flags they control.
- Fast defaults keep BPM, DR, True Peak, LUFS, Silence, Rip Quality, Favorites, and Date Created off/hidden unless enabled.
- Malformed metadata no longer prevents otherwise-decodable audio from being analyzed.

#### GUI — Now Playing Polish
- **Tray context menu** was fixed to more match the ColorMatch option when enabled
- **Queue button** added a queue button that syncs with the main window with the same Move Up/Down/Remove/Clear controls, plus an **Up Next** preview
- **Fullscreen/windowed layout presets** now save separately, so custom cover/text/lyrics/visualizer sizes and offsets persist cleanly for each Now Playing mode
- Fixed a corrupted column-visibility state that could collapse the main DataGrid down to only the AI column; the grid now repairs unusable saved/session layouts automatically
- Fixed karaoke apostrophe rendering ("it's" no longer shows as "it s")
- Fixed crash when clicking a lyric line to seek
- Fixed visualizer style dropdown highlight getting out of sync between main window and NP panel
- Fixed **multi-select "Add to Queue"** — now adds all selected files instead of just the first one

#### GUI — Loop Modes
- **Loop Off / Loop All / Loop One** cycle button added to the main playbar and the Now Playing panel
- Loop state persists across sessions; gapless track switching fully respects loop mode

#### GUI — Seek Tooltip
- Hovering over the main seek slider or the NP seek bar shows a time-preview  that follows the cursor

#### GUI — Right-Click Context Menu Flyout
- Reorganized into logical submenus: **Favorites**, **Metadata**, **Analyze / Identify**, **Spectrogram**, **File Operations** — flyouts expand inline to the right, reducing menu height for large file lists

#### GUI — File Operations
- **Rename: Add [Bitrate]** / **Rename: Add [Real Bitrate]** — appends the reported or analyzed bitrate to selected file path(s) to a `.m3u` file (creates if missing)

#### GUI — Analysis Settings
- **Silence gap threshold** — minimum silence duration to flag (default 500 ms), with enable/disable toggle
- **Edge skip zone** — suppress silence flags in the first/last N seconds to avoid false positives on intros/outros
- **Always Full Analysis** — force a complete sample pass even when individual detectors are disabled
- **Frequency Cutoff Allow** — files whose cutoff meets or exceeds a configurable Hz threshold (default 19,600 Hz, off by default) are not flagged as low-quality upconverts
- **RIP Quality** now displays in the Now Playing panel specs when enabled and available

#### GUI — Settings Reorganization
- Settings is now organized into 7 tabs: **Appearance**, **Playback**, **Analysis**, **Cache & Files**, **Export**, **Integrations**, **About**
- **Quick Rename Patterns** (Cache & Files): choose from 3 filename patterns
- **Default Folders** (Cache & Files): set default Copy, Move, and Playlist destinations
- Settings header title is now centered and slightly higher

#### GUI — Playbar Themes
- New **"Follow Theme"** playbar theme option makes the playbar/visualizer colors automatically match the selected app color theme

#### GUI — Abstract Visualizer Removed
- The Abstract (Wave Lines) visualizer has been **removed** for being too glitchy/unreliable — it may return in a future update
- Visualizer style count reduced from 7 to **6** (Bars, Mirror, Particles, Circles, Scope, VU Meter)
- If you have a suggestion for what it should look like if it is to return, send suggestions or suggestions for other new visualizer types are always welcome

#### GUI — AI Detection: Three-State Verdict
- AI column now shows **Yes / Possible / No** (thresholds: ≥70% Yes, 35–70% Possible, <35% No) derived from all enabled detectors; confidence percentage shown below the verdict
- Row highlighting: Possible = amber, Yes = orange/red, No = neutral

#### CLI — Interactive Scan Control
- Press **`p`** during a scan to pause/resume — shows `[FINISHING IN-FLIGHT...]` while workers drain, then `[PAUSED]`; press **`s`** to stop early with `[STOPPING…]` keeping the progress line live until all threads complete (`q` still works for backward compatibility)
- ETA is **off by default**; pass `--eta` to enable it
- Progress updates in place (ANSI cursor positioning); non-ANSI terminals fall back to `\r` overwrite
- Cursor is now hidden during scans to reduce visual clutter
- Completion message printed once; early-stop shows "Scan stopped. X of Y files processed."

#### CLI — Fun Animations
- A mix of star/star like symbols that rotate, rotating scanning phrases (40 entries), rotating tips (16, suppressed with `--no-tips`), and 10 witty completion messages

#### CLI — Config File Support
- `%APPDATA%\AudioAuditor\config` — persistent default flags loaded on every run
- Interactive `config` command launches a guided setup wizard
- `--no-config` skips the config file for a single run

#### CLI — Stdin Pipe Support
- `analyze` and `export` accept file/directory paths piped via stdin (e.g. `echo "D:\Music" | audioauditor analyze`); capped at 50,000 paths

#### CLI — Batch Metadata + Dry Run
- `metadata set` now accepts a directory path to batch-edit every audio file in the folder
- `--dry-run` previews all metadata changes without writing them

#### CLI — AI Detection Parity
- `analyze`, `export`, `info`, and JSON output include the three-state verdict and confidence score
- `info <file>` leads with `AI Detection: {Verdict} ({Confidence}% confidence)`
- JSON adds `aiVerdict` and `aiConfidence` fields; summary counts Yes / Possible / No separately

---

### Fixes

#### Audio — Playback Start Volume Spike
- Extended start-of-play fade-in from 60 ms → 150 ms for a smoother beginning on all formats
- Fixed gapless track switch: removed the `ApplyVolume()` call that briefly set full volume before the fade timer zeroed it, causing a loud pop between gapless tracks
- Added resume-from-pause fade guard: a quick 80 ms fade corrects any volume deviation on resume

#### Audio — Silence Edge-Skip Detection
- Fixed the leading-edge suppression in `RunFullFilePass` using a relative position instead of absolute file position — if a track had 6 seconds of intro silence and a gap appeared at 10 seconds, `silRunStart` was measured from the first audio (4 s) and incorrectly fell inside the 5-second edge zone, suppressing the gap
- Removed a broken trailing-edge check in `DetectSilence` that used the running total of frames read so far (`totalFrames`) rather than the actual file length; after the first edge-skip duration this evaluated true for nearly every frame, causing all mid-track gaps to be silently discarded when edge-skip was enabled

#### GUI — Gapless Now Playing Desync
- `Player_GaplessTrackChanged` now calls `NpSetTrack` so the Now Playing panel updates title, artist, specs, and lyrics on seamless track switches

#### GUI — Now Playing Performance
- Album cover loading and color extraction offloaded to background threads — switching to/from Now Playing no longer freezes the UI on large art
- Main-window album cover updates also offloaded — selecting a new track is noticeably snappier

#### GUI — Lyrics Highlight Reliability
- Dispatch priority changed from `Loaded` → `Render` for faster sync after lyrics load
- One-time catch-up flag on the NP update timer forces an immediate highlight re-evaluation after any track change or lyrics fetch, preventing the "found but not highlighting" stall

#### GUI — Skip Robustness
- Skip-to-next now shows the failing filename and full path instead of a context-free "format not supported"
- `AudioPlayer` resets EQ/spatial/crossfade state after a failed load so subsequent tracks play normally
- Queue auto-advances past a bad file; a consecutive-failure counter (max 3) prevents infinite skip loops

#### GUI — Scan: Wrong File Count with .m3u in Folder
- Dropping a folder containing `.m3u` playlist files no longer doubles the file count — playlists inside folders are not expanded (audio files are already collected directly); dropping a `.m3u` file directly still expands correctly
- Added intra-batch deduplication so the same path can never appear twice in one scan

#### GUI — Scan: Files Dropped When SH Labs AI Is Enabled
- Fixed a bug where stopping a scan (or an SH Labs API timeout) caused entire files to disappear from results instead of just omitting the AI result — all completed audio analysis is now retained

#### GUI — Magma Colormap on Live Spectrogram
- Fixed the Scientific / Magma perceptual gradient not applying to the live spectrogram display — it was only passed to saved exports

#### GUI — Clipping Column Width
- Default width reduced from 250 → 120 px; "No" and "Clipping at 0:30" both fit comfortably

#### Lyrics — Provider Fallback
- All lyric provider failures now log to `System.Diagnostics.Debug` with provider name and exception details
- Auto mode now falls back **LrcLib → Netease → Musixmatch** (previously stopped at Netease)

#### Audio Format Support Cleanup
- Removed `.shn`, `.ra` / `.ram`, and `.caf` from the supported extension list — no Windows Media Foundation decoder exists on standard Windows 10/11; these formats were silently failing to analyze

#### CLI — Export Status Filter
- `export --status` now correctly filters output rows (was a no-op previously)

#### GUI — Scan Progress Reliability
- Fixed scan progress occasionally appearing "stuck" at 99% — wrapped batch processing in `try/finally` to guarantee `_activeBatches` decrement even when an exception occurs
- Removed `ThreadPriority.BelowNormal` from analysis worker threads — restores full scan throughput without CPU throttling

#### GUI — Spectrogram Compare Crash
- Fixed `SpectrogramCompareWindow` crash when opening comparison — it was attempting to decode audio files as bitmap images; now correctly generates spectrograms on background threads via `SpectrogramGenerator.Generate()`

#### GUI — Spectrogram Export Black Padding
- Fixed exported spectrogram PNGs having massive empty black space to the right for short audio files — `SpectrogramGenerator.GenerateRawPixels` was always returning `columns = requestedWidth`, but the sequential `ISampleProvider` cannot seek backward for FFT overlap. When the natural hop size fell below the FFT window size, the reader ran out of samples after `rangeFrames / fftSize` columns and all remaining columns were filled with silence (-200 dB). Now the generator caps `columns` to what the audio actually supports and falls back to non-overlapping windows when overlap isn't possible, producing a fully-filled spectrogram with no black padding

#### GUI — Lyric Menu Polish
- Added checkmark glyph to the lyric save context menu so the active save mode is visually indicated

#### GUI — Guided Tour Removed
- The first-time guided tour and layout hint have been removed to reduce onboarding friction

#### GUI / CLI — Scan Performance
- Fixed severe scan stalling caused by a blocking `GC.Collect(2)` + 10-second sleep loop that triggered on every file when memory usage exceeded the 25 % default limit. Replaced with a lightweight gen-0 hint.

#### GUI — Volume Persistence
- Volume level is now saved across sessions.

#### GUI — Color Match Stability
- Fixed color-match resetting to the default theme when skipping tracks or switching between Now Playing and the main window.

#### GUI — Lyric Seek Crash
- Fixed crash when clicking a lyric line to seek during active scanning.

---

### Performance

- Spectral analysis segments reduced from 200 → 100: roughly halves seek/decode cycles in the spectral pass (~30–40% of per-file time) while retaining accurate frequency cutoff detection
- Analysis tasks dispatched in chunks of 500 instead of one giant batch — prevents thousands of simultaneous tasks when scanning large folders

---

### Security

- **Batch Rename — path traversal**: sanitized path inputs and verified targets stay within the intended directory
- **Archive extraction — ZIP slip**: validated extracted entry paths before writing, with limits on total size and entry count to prevent abuse
- **External process calls**: hardened argument handling to prevent injection via file paths
- **Proxy worker**: fixed a signature verification issue and hardened request sanitization
- **Temp directory entropy**: increased randomness of temporary directory names
- **SMTC cover temp file**: temp cover art now uses randomized filenames per session
- **External program launches**: hardened process startup to prevent argument injection

---

### Integrity Hardening

- Added runtime tamper-detection checks that verify expected assembly structure
- Diagnostics are logged locally only and never shown to users or block startup

---

### Audio Format Support

- **TTA** (True Audio) — decoded via Windows Media Foundation
- **MPC / MP+** (Musepack) — decoded via Windows Media Foundation (requires codec)
- **SPX** (Speex in Ogg) — metadata read via TagLib#
- **MP2** — MPEG Layer II (broadcast/radio)
- **M4B** — MPEG-4 audiobook container
- **M4R** — iPhone ringtone (M4A)
- **MP4** — MPEG-4 audio container
- **3GP / 3G2** — 3GPP/3GPP2 mobile audio
- **AMR** — Adaptive Multi-Rate voice codec
- **AC3** — Dolby AC-3 / Dolby Digital surround
- **MKA** — Matroska audio container
- **WEBM** — WebM audio (Opus/Vorbis)
- **TAK** — Tom's lossless Audio Kompressor

---

## v1.6.0

### New Features

- **Now Playing Panel** — Full immersive Now Playing experience. Click the album cover or press the expand button on the playbar to open a two-column panel: left side shows the album cover with color-matched glows and the song title, right side displays synced lyrics. Background gradient is extracted from the album art for a cohesive look
- **Lyrics System** — Automatic synced lyrics with multiple providers: embedded tags, local `.lrc` files, LrcLib, Netease Music, and Musixmatch. Cycle through providers with the source button. Lyrics auto-scroll and highlight the current line in sync with playback. Click any lyric line to seek to that timestamp. Drag-and-drop `.lrc` files directly onto the lyrics panel to load them
- **Lyrics Translation (beta)** — Translate lyrics to any supported language in real-time. Auto-detects the source language or lets you set it manually
- **Karaoke Mode (beta)** — Word-by-word lyric highlighting that illuminates each word as it's sung, with smooth color transitions
- **Album Color-Match Theming** — Extracts dominant colors from the album cover and applies them to the NP panel background, glows, and visualizer accent colors for a fully themed experience
- **Layout Customization** — Adjust album cover size and position, title size and position, artist/up-next position, lyrics size and position, and visualizer size and position via a popup with live-preview sliders. Position offsets move elements freely without clipping. All preferences persist across sessions
- **Visualizer Placement Options** — Choose between full-width visualizer bar above the playbar or a compact visualizer strip under the album cover
- **Next Track / Artist Preview** — Shows the upcoming track or current artist below the album cover. Click to toggle between artist and up-next display
- **NP Seek Bar** — Dedicated seek slider in the Now Playing panel with proper drag handling — no more position jumping while dragging
- **Integrity Verification** — Built-in checks to verify the application hasn't been tampered with. If AudioAuditor detects modifications to its binaries, it warns users and directs them to the official download. This protects against malware-laced repackages that have been circulating online. Fork-friendly — only activates for builds using the AudioAuditor name

### CLI

- **Interactive Mode** — Launch the CLI with no arguments (or double-click the exe) to enter a persistent REPL session with colored prompts, built-in `cd`/`ls`/`clear` navigation, drag-and-drop path support, and auto-scan on pasted paths
- **Full Analysis Parity** — CLI now supports every analysis feature from the GUI: True Peak (dBTP), integrated LUFS, Dynamic Range, Rip/Encode Quality, SH Labs AI detection, Fake Stereo, Silence Detection, Clipping, MQA, and BPM
- **Analysis Toggle Flags** — Fine-grained control over which checks run: `--no-true-peak`, `--no-lufs`, `--no-dynamic-range`, `--no-clipping`, `--no-mqa`, `--no-silence`, `--no-fake-stereo`, `--no-bpm`, `--fast` (skips DR/TP/LUFS/rip), plus opt-in `--experimental-ai`, `--rip-quality`, `--shlabs`
- **Expanded JSON Output** — `--json` now emits 20+ fields per file including `truePeakDbTP`, `lufsIntegrated`, `dynamicRange`, `ripQuality`, `fakeStereo`, `silenceDetected`, `clipping`, `mqaDetected`, `bpm`, `shLabsConfidence`, `shLabsAiProbability`, `cueSheet`, and more
- **Detailed Info Upgrades** — `info` command output now includes True Peak, LUFS, Rip Quality, SH Labs AI analysis, and Cue Sheet sections
- **Spectrogram Generation** — Generate spectrograms as PNG images for individual files or entire folders via cross-platform SkiaSharp rendering

### Improvements

- **CLI Update Check** — The CLI now properly waits (up to 2 seconds) for the background update check to finish before exiting, so update notifications are no longer silently dropped on fast commands
- **CLI Version Fallback** — Fixed stale hardcoded fallback version string
- **ASCII Art Logo** — Fixed alignment inconsistencies in the startup banner

### Fixes

- **Occlusion Check Timer Leak** — Fixed event handler leak where every window deactivation created a new timer tick handler without removing the old one, causing duplicate handlers to accumulate over time

---

## v1.5.1

### Improvements

- **Major Analysis Speed Boost** — Spectral analysis, BPM detection, and optimizer detection now use direct seeking (WaveStream.Position) instead of reading-and-discarding to skip through audio files. For a typical 5-minute FLAC, this eliminates ~90% of wasted sample decoding
- **FFT Twiddle Factor Cache** — Pre-computes and caches cos/sin values per FFT size instead of recalculating ~15M trig calls per file. Speeds up all FFT-based analysis (spectral, BPM, optimizer)
- **Re-entrant File Adding** — Adding files while a scan is already in progress now works seamlessly instead of showing an "analysis in progress" error. New files join the existing scan with shared progress tracking
- **Clear All Stops Scanning** — Clicking "Clear All" now immediately cancels any in-progress analysis, resets all batch tracking state, and collapses the progress bar
- **Version Info in Settings** — Settings now displays the current app version and the latest version available on GitHub

### New Features

- **BPM Detection Toggle** — BPM detection can now be disabled to speed up analysis when BPM data isn't needed

---

## v1.5.0

### New Features

- **AcoustID Fingerprinting** — Identify unknown tracks via audio fingerprint using the AcoustID/MusicBrainz database. Automatically downloads fpcalc if not found. Configure your API key in Settings → Integrations
- **Fake Stereo Detection Column** — New dedicated "Fake Stereo" column in the DataGrid and all exports. Detects mono-duplicate and near-mono stereo files using inter-channel correlation analysis (thresholds: ≥0.9999 = "Mono Duplicate", ≥0.995 = "Near-Mono"). Toggleable via the Feature Config overlay
- **True Peak Measurement** — Measures inter-sample true peak level (dBTP) for each file using 4× oversampling, displayed in a dedicated column
- **LUFS Measurement** — Calculates integrated loudness (LUFS / LKFS) per ITU-R BS.1770 with K-weighting, displayed in a dedicated column
- **Rip/Encode Quality Detection (Experimental)** — Analyzes audio for signs of bad rips: zero-sector gaps, clicks/pops, stuck samples, and bit truncation. Opt-in via the feature config overlay; column hidden by default
- **Waveform Comparison** — Select two files (Ctrl+Click) and compare their waveforms in a stacked top/bottom layout with a vertical blend slider to overlay them and a horizontal offset slider for alignment. Shows correlation, RMS difference, and peak difference stats
- **Unified AI Detection Column** — The AI column now reflects results from **all** enabled detection sources (standard metadata/byte scan, experimental spectral analysis, and SH Labs API). Previously only standard detection colored the column — now if any model flags a file, the column highlights orange and displays combined results
- **Batch Rename & Organize** — Rename selected files using configurable patterns (`{artist}`, `{title}`, `{track}`, etc.) with collision detection and optional folder organization
- **Duplicate Detection** — Scan loaded files for duplicates by metadata (artist + title) and file fingerprint (size + duration)
- **Metadata Strip Tool** — Strip all metadata tags from selected audio files (removes ID3, Vorbis comments, APE tags, etc.)
- **Playlist Import (M3U / PLS)** — Import `.m3u`, `.m3u8`, and `.pls` playlist files; resolves relative and absolute paths and loads contained audio files
- **Cue Sheet Support** — Import `.cue` files; parses tracks with start/end times and adds them as virtual entries with full analysis
- **Feature Config Overlay** — On first launch of each new version, a configuration overlay lets you enable/disable optional features.
- **Multi-Select in File Grid** — DataGrid now supports extended selection (Ctrl+Click, Shift+Click) for waveform comparison and batch operations

### Improvements

- **Export Service — "Real" Status Label** — Export reports now show "Real" instead of the internal "Valid" enum name for files that pass quality check
- **Themed Metadata Strip Window** — The metadata strip confirmation window now respects the current app theme

### Safety

- **Seek Audio Blast Protection** — Fixed a critical safety issue where seeking during playback (especially with Opus files) could produce an extremely loud burst of white noise static. Root cause: thread-unsafe Position/Read operations in custom audio readers (Opus, DSD, FLAC) allowed corrupted buffer data when the UI thread's seek collided with the audio thread's read. Now protected by 6 layers of safety: thread-safe reader locks with block alignment, WaveOut device-level volume mute during seek, seek generation counter to detect mid-read corruption, mute buffers (~500ms silence after seek), quadratic fade-in ramp, and per-sample hard limiter with NaN/Infinity protection

### Fixes

- **All Features Now Toggleable** — The 7 core analysis features (Silence, Fake Stereo, DR, True Peak, LUFS, Clipping, MQA) that were previously locked to always-on can now be individually toggled off in the feature config overlay. Disabled features are skipped during analysis and their columns are hidden from the results grid
- **Feature Toggle Startup Sync** — Fixed feature toggles not being applied on startup. Previously, disabling a feature and restarting the app would still run it until the feature config overlay was opened and saved again
- **Discord RPC Shows Selected Not Playing** — Fixed Discord Rich Presence updating to the highlighted/selected file in the grid instead of the actually playing track. Now correctly uses the right song thats playing instead of selected one.
- **Batch Rename Crash** — Fixed crash when renaming files with certain special characters in metadata

---

## v1.4.4

### New Features

- **Automatic Update Checker** — AudioAuditor now silently checks GitHub for new releases each time it starts. If a newer version is found, a popup shows the new version number with a link to download it. Enabled by default; can be turned off in Settings → Play Options → "Check for Updates on Startup"
- **CLI Update Notifications** — The CLI now checks for updates in the background while your command runs and prints an update notice at the end if a newer version is available. Pass `--no-update-check` to disable

### Fixes

- **Circle Rings Visualizer — Full 360° Circles** — Fixed the Circle Rings visualizer so bars radiate outward around the full perimeter of each circle (360°) instead of only along the top half. Each of the 5 frequency-band circles now has bars distributed evenly at all angles, matching the original intended design

---

## v1.4.3 & v1.4.2 (they got mixed together)

### New Features

- **Folder Headers in File List** — Files grouped by folder show collapsible folder header rows in the DataGrid
- **Independent Visualizer Theming** — Choose a separate color theme for the visualizer or let it follow the playbar theme
- **SH Labs AI Audio Detection** — Integration with SH Labs' AI music detection API. Analyzes audio files through a Cloudflare proxy to determine if they were generated by AI, returning a prediction, confidence score, and AI type. Limited to 15 scans/day and 100/month on the shared key; falls back to your other selected detection methods when the limit is reached
- **Custom SH Labs API Key** — Bring your own SH Labs API key in Settings → AI Detection. Audio goes directly to SH Labs with no proxy, no rate limits, and no data collection by AudioAuditor. Key is stored locally only
- **Privacy Notice for SH Labs** — A detailed privacy overlay explains exactly what data is sent, where it goes (Cloudflare proxy → SH Labs, or directly with custom key), and what is stored locally (anonymous install ID, cached results, usage counters). Shown once on first enable; reviewable anytime via the ⚠️ icon in Settings
- **Visualizer Full Volume** — New setting that makes the visualizer always respond as if volume is at 100%, even when you lower it. Keeps visuals lively at any volume level

### Visualizers

- **Particle Fountain Visualizer** — New visualizer mode where particles erupt upward from spawn points along the bottom, driven by frequency energy. Particles arc naturally with gravity and air drag, fading and shrinking as they age. Height, speed, and color intensity all react to the music
- **Mirrored Bars Visualizer** — Frequency bars extend both up and down from the center, creating a symmetrical mirror effect. Bottom reflection renders at 60% opacity for a natural mirror look
- **Circle Rings Visualizer** — Five frequency-range circles arranged in a row, each assigned to a different part of the spectrum (sub-bass, bass, mids, upper-mids, highs). Each circle has radiating bars around its perimeter that react to the energy in its assigned frequency band
- **Oscilloscope Visualizer** — Real-time waveform display showing the actual audio signal shape. Renders and starts as a smooth connected line but then changes according to the music playing
- **Abstract Visualizer** — Infinite zoom tunnel with concentric polygon rings/other shapes/lines that scale outward, react to music energy
- **VU Meter Visualizer** — Classic DJ-style stacked block meter with theme-aware gradient colors.
- **Visualizer Style Cycling** — Click the "Style" button in the visualizer toolbar to cycle between all 7 modes: Bars → Mirror → Particles → Circles → Scope → Abstract → VU Meter. Preference is saved across sessions

### Improvements

- **Rainbow Playbar Fix** — Rainbow Bars playbar theme now properly cycles through all hues in real-time. The waveform gradient, shuffle button, volume slider, and all accent elements animate through the full color spectrum instead of being stuck on green
- **Discord Rich Presence Overhaul** — Now shows elapsed time and song duration progress bar. Fetches album art from Last.fm (when ID is configured). Play/pause state shown now. Automatic reconnection on connection failure. Reduced throttle with instant updates on play/pause state changes, Removed unused display modes ("Listening to Music on AudioAuditor" and "Listening to Music"). "Track Details" is now the default. Status text changed from "Playing" to "Listening". AudioAuditor name is now a clickable link to audioauditor.org. Fixed timer showing countdown instead of elapsed time
- **Winget Installation Option** - Added a new way to install the GUI and or CLI through Winget
- **Experimental AI Detection — 4 New Checks** — Added Spectral Centroid Stability (detects AI's unusually stable tonal balance), Dynamic Uniformity (detects uniform loudness), Peak Saturation (detects hard-clipping used to destroy watermarks in transients), and Crest Factor Homogeneity (detects aggressive uniform limiting applied to suppress dynamic watermarks). Experimental spectral AI detection now runs 7 checks total instead of 3. The two obfuscation-artifact checks (peak saturation, crest factor) are supporting-only flags that cannot trigger detection alone, avoiding false positives on heavily mastered or clipped tracks
- **AI Watermark Detection — UTF-16 Scanning** — Now detects AI service identifiers embedded in UTF-16 LE encoding (commonly found in ID3v2 frames that TagLib cannot parse), catching markers previously missed by ASCII-only scanning
- **AI Watermark Detection — Expanded Markers** — Added Chirp-v4/v5 model identifiers for newer Suno AI models

### Fixes

- **Fixed resource leaks in audio decoder fallback chains** — Reader objects are now properly disposed when an intermediate step throws during format detection, preventing handle/memory leaks after scanning many corrupted files
- **Light Theme Selected Row Readability** — Fixed selected/playing row text being invisible on the Light theme. DataGrid cells now correctly apply the selection background color so white text is readable
- **Other general fixes & improvements**

---

## v1.4.1

### New Features

- **Experimental Spectral AI Detection** — New opt-in setting that uses audio signal analysis to detect AI-generated music. Performs three spectral checks: ultrasonic energy excess (abnormal energy above 16 kHz), high-frequency stereo correlation (unnaturally identical L/R channels above 4 kHz), and spectral regularity (too-smooth spectral patterns across frames). Requires 2+ flags to mark a file as suspicious. Enable in Settings → Experimental or via `--experimental-ai` CLI flag. Note: this is experimental and may produce false positives

### Improvements

- **BPM Detection Overhaul** — Completely rewritten BPM detection using multi-band spectral flux onset detection with harmonic/subharmonic disambiguation. Now analyzes 60 seconds (skipping intros) instead of 30, uses frequency-band weighted analysis (kick/bass bands prioritized), adaptive thresholding, autocorrelation peak picking, and perceptual tempo preference for the 80–160 BPM range. Fixes issues where songs were incorrectly detected at half tempo
- **AI Detection Refined** — Added more verifiable metadata markers and embedded byte patterns (service domains, watermark systems, known tag fields). Removed aggressive heuristics that caused false positives on legitimately tagged files
- **CLI `--experimental-ai` flag** — Enables spectral AI detection for `analyze` and `info` commands from the command line

### Fixes

- **Fixed hi-res lossless false positives** — Files at 48/96/192 kHz sample rates were incorrectly flagged as "Fake" because the algorithm required spectral content up to 90% of Nyquist (e.g. 43 kHz for 96 kHz files), which is far beyond what any music contains. Now uses an absolute frequency floor: if content reaches 19.5 kHz+, the file is considered genuine regardless of sample rate. This also fixes the "24 kbps actual bitrate" reports that appeared on legitimate 24-bit lossless files
- **Reduced lossless Fake threshold** — Lowered the "Fake" bitrate cutoff from ≤160 kbps to ≤128 kbps. Files with estimated source quality between 128–160 kbps now report as "Unknown" instead of "Fake", reducing false positives on recordings with natural high-frequency rolloff
- **Support Links Added** — A **one time** non invasive pop up that shows only the first time audio files were scanned using the program, **after you dismiss it, it will never show again :)** also small non-invasive "Support AudioAuditor ❤" link in footer bar which opens the Ko-fi donate page. **Right-click to dismiss permanently**
- **Other general fixes & improvements I forgot about lol**

</details>
