# Optional FFmpeg packages

Run `python tools/ffmpeg/Build-Packages.py` with Docker and GnuPG installed. This downloads pinned official release sources, verifies every SHA-256, authenticates FFmpeg's signature against the pinned project signing key, and builds Windows x64 and Linux x64/ARM64 tools. Linux packages require glibc 2.36 or newer. macOS uses an existing installation.

The build enables LAME, Vorbis and Opus to retain existing conversion formats. GPL, nonfree, version-3-only components, automatic dependency detection and FFmpeg network protocols are disabled. Windows Opus uses `_FORTIFY_SOURCE=0` because MinGW does not supply the corresponding glibc functions; Opus's own hardening checks remain enabled.

Each ZIP includes FFmpeg, FFprobe, complete license notices, matching source archives, verified source hashes, signature evidence, this build recipe, FFmpeg configuration and toolchain package versions. The Debian toolchain image is pinned by digest. No source patch is applied.

Packages go to `final-releases/3.0.0/Extended-Formats/`; existing packages are never overwritten. The generated catalog pins each URL, archive size, archive SHA-256 and every extracted file's SHA-256. Rebuild AudioAuditor after generating the embedded catalog.

Publish the exact ZIP assets with the application under `V3.0.0` when preparing the release. Preparing packages does not upload them or create a release. The application refuses downloads that differ from the embedded catalog.

To rebuild from an extracted binary/source ZIP without an AudioAuditor checkout, run `python sources/build/Build-Packages.py` from the package root. The script reuses the included official source archives after checking their pins and signature. Docker and GnuPG are required. Build outputs go into `_local/ffmpeg-build/out/`; rebuilt ZIPs and their catalog go into `final-releases/3.0.0/Extended-Formats/`. The embedded application catalog is updated only when an AudioAuditor source checkout is present.
