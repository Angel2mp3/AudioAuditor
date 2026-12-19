namespace AudioQualityChecker.Models;

/// <summary>
/// One open-source library/runtime credited in the GUI's Credits window and the CLI's
/// `credits` command. Keep this list in sync with the "Technology" table in README.md.
/// </summary>
public enum OpenSourceCreditCategory
{
    BundledComponent,
    OptionalDetectorPack,
    OptionalExternalTool
}

public readonly record struct OpenSourceCredit(
    string Name,
    string By,
    string License,
    string Usage,
    string Url,
    string NoticeFile,
    OpenSourceCreditCategory Category = OpenSourceCreditCategory.BundledComponent)
{
    // Runtime libraries, bundled assets, and optional tools used by the application — mirrors
    // README.md. Build/test tooling and the web build are intentionally excluded.
    // NoticeFile = the bundled license file name embedded under Third.Party.Notices.
    // One list covers both frontends, so it spans everything the project ships: a few entries
    // are GUI-only (WPF, Discord RPC, DPAPI), SkiaSharp is CLI-only, and the two fonts ship only
    // in the cross-platform build. Callers that render it say so rather than filtering, since
    // every entry is a real dependency of the project.
    //
    // The fonts are here because that build redistributes their files; OFL 1.1 requires the
    // copyright notice and license travel with them. The Windows font picker needs no entry —
    // it only names families already installed on the user's machine and ships no font data.
    public static readonly OpenSourceCredit[] All =
    {
        new("NAudio", "Mark Heath", "MIT",
            "Audio playback, waveform reading, the sample-provider pipeline, FFT analysis, crossfade mixing, and all audio I/O.",
            "https://github.com/naudio/NAudio", "NAudio-LICENSE.txt"),
        new("NAudio.Vorbis", "Andrew Ward", "MIT",
            "OGG Vorbis audio file decoding and playback support.",
            "https://github.com/naudio/Vorbis", "NAudio.Vorbis-LICENSE.txt"),
        new("NLayer", "Mark Heath & Andrew Ward", "MIT",
            "MPEG/MP3 decoder — enables MP3 analysis on Linux/macOS (and as a Windows fallback) where Media Foundation isn't available.",
            "https://github.com/naudio/NLayer", "NLayer-LICENSE.txt"),
        new("Concentus & Concentus.OggFile", "Logan Stromberg", "MIT / BSD",
            "Decodes .opus files.",
            "https://github.com/lostromb/concentus", "Concentus-LICENSE.txt"),
        new("TagLib#", "Mono Project", "LGPL-2.1",
            "Reading and writing audio metadata tags across all supported formats (ID3v2, Xiph Comment, APEv2, M4A atoms).",
            "https://github.com/mono/taglib-sharp", "TagLibSharp-LICENSE.txt"),
        new("ClosedXML", "ClosedXML Contributors", "MIT",
            "Excel workbook generation with styled cells, headers, and auto-fit columns.",
            "https://github.com/ClosedXML/ClosedXML", "ClosedXML-LICENSE.txt"),
        new("discord-rpc-csharp", "Lachee", "MIT",
            "Discord Rich Presence client for showing playback status.",
            "https://github.com/Lachee/discord-rpc-csharp", "discord-rpc-csharp-LICENSE.txt"),
        new("SharpCompress", "Adam Hathcock", "MIT",
            "Archive extraction support (ZIP, RAR, 7Z, TAR).",
            "https://github.com/adamhathcock/sharpcompress", "SharpCompress-LICENSE.txt"),
        new("SkiaSharp", "Mono Project / Microsoft", "MIT",
            "Cross-platform 2D rendering — draws the CLI's spectrogram PNGs on Windows, Linux, and macOS.",
            "https://github.com/mono/SkiaSharp", "SkiaSharp-LICENSE.txt"),
        new("Microsoft.Data.Sqlite", "Microsoft", "MIT",
            "Stores the scan cache and audio fingerprints, so a lookup reads one file's result instead of the whole cache.",
            "https://github.com/dotnet/efcore", "Microsoft.Data.Sqlite-LICENSE.txt"),
        new("SQLitePCLRaw", "Eric Sink / SourceGear", "Apache-2.0",
            "Packages the native SQLite library for every supported platform.",
            "https://github.com/ericsink/SQLitePCL.raw", "SQLitePCLRaw-LICENSE.txt"),
        new("SQLite", "SQLite authors", "Public domain",
            "The embedded database engine behind the scan cache.",
            "https://sqlite.org", "SQLite-NOTICE.txt"),
        new("TrueHD / MLP — truehd / truehdd", "Rainbaby", "Apache-2.0",
            "Parser, verifier and PCM decoder based on truehd/truehdd and OAMD. C# port and modifications by Angel2mp3.",
            "https://github.com/truehdd/truehdd", "TrueHD-LICENSE.txt"),
        new("FFmpeg", "FFmpeg team", "LGPL-2.1-or-later",
            "Optional executable for audio conversion, container extraction and fallback decoding. Extended Formats can install a verified LGPL build, or use an existing installation.",
            "https://ffmpeg.org", "ffmpeg-LICENSE.txt", OpenSourceCreditCategory.OptionalExternalTool),
        new("Chromaprint / fpcalc", "Lukas Lalinsky and contributors", "MIT / LGPL-2.1",
            "Optional executable for AcoustID audio fingerprinting. Supported Unix packages include a verified build, and existing installations remain supported.",
            "https://github.com/acoustid/chromaprint", "chromaprint-LICENSE.txt", OpenSourceCreditCategory.OptionalExternalTool),
        new("cambia", "arg274", "MIT",
            "Optional CD Rip Checker executable for parsing EAC, XLD, and whipper logs and scoring them with the OPS deduction model. Supported Unix packages include a verified build, and existing installations remain supported.",
            "https://github.com/rokkhonorg/cambia", "cambia-LICENSE.txt", OpenSourceCreditCategory.OptionalExternalTool),
        new("c2patool / c2pa-rs", "Content Authenticity Initiative", "MIT OR Apache-2.0",
            "Validates C2PA Content Credentials and their asset bindings locally.",
            "https://github.com/contentauth/c2pa-rs", "c2patool-THIRD-PARTY-NOTICES.txt"),
        new("AudioSeal", "Meta Platforms", "MIT",
            "Optional local waveform-watermark detector model and architecture.",
            "https://github.com/facebookresearch/audioseal", "AudioSeal-LICENSE.txt", OpenSourceCreditCategory.OptionalDetectorPack),
        new("PerTh", "Resemble AI", "MIT",
            "Optional local perceptual-threshold watermark detector model and architecture.",
            "https://github.com/resemble-ai/Perth", "PerTh-LICENSE.txt", OpenSourceCreditCategory.OptionalDetectorPack),
        new("AI detector pack runtime", "Python, PyTorch, NumPy, and package contributors", "Multiple",
            "Optional CPython runtime and pinned Python packages used exclusively by the separately distributed AudioSeal/PerTh detector pack.",
            "https://github.com/Angel2mp3/AudioAuditor", "AI-Detector-Pack-THIRD-PARTY-NOTICES.txt", OpenSourceCreditCategory.OptionalDetectorPack),
        new("Selawik", "Microsoft", "SIL OFL 1.1",
            "Metric-compatible Segoe UI substitute — the bundled UI font on Linux and macOS builds, where Segoe UI cannot be redistributed and so is absent.",
            "https://github.com/microsoft/Selawik", "Selawik-LICENSE.txt"),
        new("Inter", "The Inter Project Authors", "SIL OFL 1.1",
            "Bundled UI typeface for the cross-platform build.",
            "https://github.com/rsms/inter", "Inter-LICENSE.txt"),
        new("System.Security.Cryptography.ProtectedData", "Microsoft", "MIT",
            "Encrypts your saved scrobbler credentials using Windows DPAPI.",
            "https://www.nuget.org/packages/System.Security.Cryptography.ProtectedData", "dotnet-runtime-LICENSE.txt"),
        new(".NET", "Microsoft", "MIT",
            "Application runtime.",
            "https://github.com/dotnet/runtime", "dotnet-runtime-LICENSE.txt"),
        new("WPF", "Microsoft", "MIT",
            "UI framework — all windows, controls, data binding, styling, and rendering.",
            "https://github.com/dotnet/wpf", "dotnet-wpf-LICENSE.txt"),
    };
}
