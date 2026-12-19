Optional extended audio formats
===============================

Open Settings > Extended Formats and choose Enable extended formats to install
verified FFmpeg tools. Setup downloads only after activation and needs no
administrator access or PATH changes. Select installed FFmpeg uses an existing
executable instead. Sidecar and PATH discovery remain available.

The optional tools enable additional decoders, encoded conversion and TrueHD/MLP
container extraction. Raw TrueHD/MLP decoding and native WAV/RF64 conversion use
AudioAuditor's managed decoder and do not require FFmpeg.

CLI setup: audioauditorcli ffmpeg install
Status:    audioauditorcli ffmpeg status
Removal:   audioauditorcli ffmpeg remove

Manual sidecars:
  third-party/ffmpeg/ffmpeg.exe and ffprobe.exe (Windows)
  third-party/ffmpeg/ffmpeg and ffprobe (Linux/macOS)

Automatic packages are LGPL builds from signature-verified official FFmpeg
release source. Package SHA-256 values and file hashes are pinned in AudioAuditor.
Matching sources, license texts and build instructions accompany those packages.
FFmpeg runs as a separate executable; no FFmpeg library is loaded or linked into
AudioAuditor. Existing installations may use different build options and licenses.

Project and source: https://ffmpeg.org
See Third.Party.Notices/ffmpeg-LICENSE.txt for notices and source information.
