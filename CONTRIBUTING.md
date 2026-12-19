# Contributing to AudioAuditor

Bug fixes, documentation corrections, and focused feature improvements are welcome. Start with one observable behavior. A contribution does not need to understand or reorganize the whole application.

For a bug report, include the application version, operating system, steps to reproduce, expected result, and actual result. Share a small generated or redistributable audio sample when possible. Remove private paths, metadata, and credentials from logs.

Discuss changes to analysis verdicts, settings formats, playback sequencing, or architecture in an issue before investing in a large implementation. Small fixes can go straight to a pull request.

## Licensing

Contributions to AudioAuditor are distributed under [GPL-3.0-only](LICENSE). Separately licensed components retain their existing terms. Preserve their notices and identify third-party material in your contribution.

## Build and run

Install Git and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The WPF application requires Windows. The [release source archive](https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.0/AudioAuditor-3.0.0-Source.zip) includes the Linux desktop beta. Visual Studio is optional; for IDE development, install its .NET desktop development workload.

Run these commands from the repository root:

```powershell
git clone https://github.com/Angel2mp3/AudioAuditor.git
cd AudioAuditor
dotnet build "Audio Quality Checker.sln"
dotnet run --project AudioQualityChecker.csproj
```

Name the solution explicitly: the root contains both a solution and a project. The shipping solution builds WPF, CLI, Core, the codec worker, and public regression tests.

The CLI can be developed separately on Windows, Linux, or macOS:

```powershell
dotnet build AudioAuditorCLI/AudioAuditorCLI.csproj
dotnet run --project AudioAuditorCLI/AudioAuditorCLI.csproj -- --help
```

Source builds work without paid API accounts. Optional online verification uploads directly to the selected provider with the user's own key and consent. FFmpeg and cambia are optional external executables; see [the decoder setup instructions](README.md#supported-formats) and [FFmpeg sidecar instructions](third-party/ffmpeg/README.txt).

## Find the right part of the code

| Location | Responsibility |
| --- | --- |
| `AudioAuditor.Core/Services/` | Analysis, decoding, metadata, persistence, and other shared behavior |
| `AudioAuditor.Core/Models/`, `Abstractions/`, `Theming/` | Results, settings contracts, and shared theme data |
| `Windows/` | WPF windows, event handlers, scan publication, and UI coordination |
| `Services/` | Desktop playback and theme services; some files are linked into other projects |
| `AudioAuditorCLI/` | CLI arguments, commands, output, and interactive mode |
| `Converters/`, `Resources/` | WPF converters, icons, and other application assets |
| `Third.Party.Notices/`, `third-party/` | License notices and external-tool integration files |

Files declaring the same `partial class` are one class. Splitting `MainWindow`, `AudioAnalyzer`, or `ThemeManager` across files improves navigation, but those files still share private fields. Search every partial and caller before changing shared state. Read the project files when checking whether a source file is compiled directly or linked into another frontend.

Three useful routes through the application:

| Change | Trace the behavior |
| --- | --- |
| Import or analysis | `Windows/MainWindow.Import.cs` discovers sources; `Windows/Analysis.cs` schedules analysis and publishes results; `AudioAuditor.Core/Services/AudioAnalyzer.cs` and its partials produce measurements. CLI callers live in `Program.Commands.cs`. |
| Playback | `Windows/Playback.cs` handles UI requests and queue advancement; `Services/AudioPlayer.cs` and its crossfade, gapless, and preload partials manage playback. |
| Settings | `Windows/SettingsWindow*` updates desktop settings; `Services/ThemeManager.Persistence.cs` reads/writes them; Core `OptionsFileStore` preserves shared keys and `NowPlayingSettings` owns shared Now Playing settings. |

A parser, formatter, or documentation correction is a useful first contribution. Keep feature logic in an existing shared service when both frontends need it. A file split alone does not establish a new architectural boundary.

## Verify a change

Build and run the public regression tests on Windows:

```powershell
dotnet test "Audio Quality Checker.sln" -c Release
```

For portable Core and CLI work on Linux or macOS:

```sh
dotnet build AudioAuditorCLI/AudioAuditorCLI.csproj -c Release
dotnet test AudioAuditor.Core/RegressionTests/AudioAuditor.RegressionTests.csproj -c Release
```

The public suites live in `AudioAuditor.Core/RegressionTests/` and `AudioAuditor.Core/RegressionTests.Windows/`. They generate their own audio fixtures and isolate settings in temporary directories. No private music, credentials, optional online provider, or local benchmark suite is required. CI runs the shipping Windows build and tests, plus portable Core/CLI checks on Linux and native macOS CLI checks on Intel and Apple Silicon.

For BPM changes, compare exact tempo error and half/double-tempo mistakes separately. Preserve an uncertain or unavailable outcome when evidence is weak. Quality/bitrate thresholds are a separate behavior and must not change as a side effect of tempo work. Integrity fixtures should include clean audio, truncation, invalid samples, checksum failures, and unsupported checks.

The optional generated BPM performance check uses `AUDIOAUDITOR_BPM_BENCHMARK=1` with the public Core suite and filter `FullyQualifiedName~BpmBenchmark`. It compares a matched 60-second analysis window, reports runtime and allocations separately, and needs no external recordings.

Startup guidance is keyed to content revisions in `GuidanceState`. Increment the highlights revision for substantial feature/navigation guidance; routine patch releases should not repeat setup. Keep setup choices staged until completion and test skip behavior without changing existing privacy settings.

Exercise the affected behavior and include the reproduction steps, expected result, and actual result in the pull request. For analysis changes, describe the sample format and expected measurements. For UI or playback changes, check the affected controls and transitions. For persistence changes, close and reopen the application to confirm the setting survives.

Use generated or redistributable samples when sharing a reproduction. Keep personal recordings, credentials, and local development files out of the pull request. The separately maintained Avalonia checkout is not required for contributions to this repository.

## Preserve compatibility

- Keep the shipping Windows application working. Do not relocate its source files as part of cleanup. Cross-platform consumers can link existing files; shared changes must preserve existing Windows behavior.
- Write shared options through `OptionsFileStore.Merge`. Preserve unknown keys and exact existing key spelling. Use `OptionsBool` for booleans and invariant culture when reading and writing numbers or dates.
- Store credentials through `CredentialStore`, never in `options.txt`. Put shared Now Playing settings in Core's `NowPlayingSettings`.
- Preserve the immediate UI-thread `AudioPlayer.Stop()` during track transitions. Its ordering prevents outgoing-track events from advancing the queue twice.
- Do not use `ICollectionView.DeferRefresh` around additions to the scan's grouped grid view; adding rows while refresh is deferred can stop scan publication.
- Keep memory limits based on `Process.GetCurrentProcess().WorkingSet64` across frontends.
- Preserve fail-closed update verification. Changes to executable asset names, checksum format, or release URL rules must keep the verifier and release tooling in agreement.
- For analysis changes, explain the expected verdict or measurement difference and provide a focused regression fixture. Do not silently retune thresholds while moving code.

## Prepare a pull request

1. Create a branch from `main` in a fork.
2. Make one focused change. Separate mechanical moves from behavior changes and avoid unrelated formatting.
3. Include clear reproduction steps and the expected behavior. Keep private recordings and service credentials out of Git.
4. Run the shipping build and verify the affected behavior as described above.
5. Describe the problem, resulting behavior, validation results, and any limits. Include scoped window or control screenshots for visual changes.

Inspect the exact file list before committing. Build outputs, personal configuration, logs, private fixtures, and secrets do not belong in a pull request. Commit and push the branch to the fork, then open a pull request against `main`.

The pull request form in `.github/PULL_REQUEST_TEMPLATE.md` repeats these checks. Report security problems privately as described in [SECURITY.md](SECURITY.md) instead of opening a public issue.
