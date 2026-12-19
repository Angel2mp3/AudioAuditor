# Analysis components

`AudioAnalyzer` and `BpmAnalysisService` retain their public entry points. Decoder
leases, spectral accumulation, tempo estimation, optimizer analysis, and full-file
contributors live here as ordinary classes. Settings are captured by
`AnalysisSettingsSnapshot` before any decoding starts.

## Sequential sample reuse

The sequential path is eligible only when a selected check already requires the
whole recording: silence, dynamic range, true peak, LUFS, or `AlwaysFullAnalysis`.
It supports mono and stereo FLAC, MP3, and WAV with a usable decoded window length,
and, on Linux and macOS, formats whose compatibility decoder is FFmpeg (AAC/M4A, ALAC,
WMA, APE, WavPack, TAK, TTA, Musepack, Speex). Those stream FFmpeg's float output
instead of writing a temp WAV: 21 files (20 M4A, one 9-minute WavPack) took 10 s instead
of 21 s with no temp file instead of a 550 MB peak, results identical. Windows keeps the
temp file: its 4 KB anonymous pipe made the same WavPack file ~10% slower. The probed duration is
an estimate, so a short decode, a failed exit or a multichannel source retries on the
compatibility path. Containers stream only after the TrueHD probe found no TrueHD track.
Other formats, unknown lengths, unsupported layouts, very short recordings, and
the optional MDCT alignment check retain the compatibility path.

On Windows, FLAC uses a continuous native reader after the managed FLAC header
reader establishes the exact sample count and format. The existing streaming
managed FLAC decoder remains the fallback. MP3 and WAV retain the platform's
existing decoder conventions. Playback readers and playback lifecycle are separate.

BPM still analyzes up to three 20-second sections, skips ten seconds for recordings
whose reported duration is at least 30 seconds, keeps channels separate, and uses
the same WDL resampler above 22.05 kHz. Existing BPM tags do not suppress detection.
Every native block also feeds the full-file contributors and window collectors.
After BPM finishes, the session drains the recording to EOF.

FLAC and WAV require their declared frame count to match EOF. MP3 decoder lengths
can be estimates: the existing decoder length schedules spectral and optimizer
windows, while actual EOF determines full-file coverage. Every selected window
must still be complete. Audio beyond the decoder's duration estimate is processed.

## Window selection and measurement corrections

Spectral analysis uses the established schedule of up to 100 windows of 4,096
frames, with the same five-percent edge exclusion and short-recording rules. The
optimizer uses its existing 16,384-frame middle window. Collectors use absolute
frame positions and bounded rings; overlapping windows retain their exact samples.
No complete recording is retained in memory.

The compatibility path seeks underlying decoder streams. Converter state can make
those seeks yield samples from different positions. Sequential windows instead use
the samples at their specified absolute positions. Spectral cutoffs, clipping,
channel correlation, and resulting quality verdicts can therefore change. Quality
thresholds and spectral arithmetic are unchanged. Fixed PCM position tests and
independent FLAC decoding validate this correction; reproducing buffered seeks is
not a correctness requirement.

Contributors and spectral results remain private until EOF and completion checks
succeed. A failed attempt discards all measurements, closes its reader, and opens
the compatibility path from the beginning. Cancellation propagates without retry.
MQA, provenance, optional AI analysis, and experimental GPU activation retain their
own paths. Auto concurrency is unchanged.

## Validation controls

### Phase profiling

Internal test hosts enable `AudioAnalyzer.DetailedPhaseProfiling` together with a
`PhaseObserver`. Both are scoped to the caller's execution context. Profiling is
disabled by default and does not change results, cache keys, or saved settings.

Sequential samples use `sequential.completed.`, `sequential.failed.`, or
`sequential.cancelled.` prefixes; ineligible sources use
`sequential.skipped.`. Failed-attempt timings remain separate from a subsequent
compatibility pass. Decoder opening, actual decoder reads, channel maxima,
spectral/window work, optimizer/window work, validation, copying, checkpoints,
and each full-file contributor are measured separately. Contributor totals include
their final completion work, including LUFS gating and true-peak finalization.

`bpm.sample-supply` is inclusive: reading a shared session also runs its full-file
contributors and window collectors. It is not decoder time. `bpm.resample`
excludes that sample-supply time; `bpm.fft-flux` and `bpm.autocorrelation` measure
tempo processing separately. The outer `sequential` total and BPM sample supply
overlap their child phases and must not be added to the exclusive phase totals.
Phase durations are elapsed time and can include scheduling delays; summing files
across workers does not give end-to-end scan time. Compare throughput with detailed
profiling disabled and measure profiling overhead separately.

### Correctness and throughput

The sequential path is the default on every platform. On Windows it passed the
correctness checks, unique-path soaks, and the ten-percent performance gate at both
11 and 22 workers. On Linux (net10 container, 207 files: FLAC, M4A, MP3, WAV and
synthetic edge cases, `--thorough`) both modes agreed on every verdict, DR, LUFS,
LRA, true peak, BPM, cutoff and clipping value; the only difference was stereo
correlation on a 4-second file (0.98 vs 0.9828, same fake-stereo result). Two runs
each took 239/232 s sequential against 250/246 s compatibility. macOS shares the
same managed decoders. `AUDIOAUDITOR_SEQUENTIAL_ANALYSIS=0` selects compatibility
analysis. Cache revision 13 invalidates earlier measurements;
fingerprints also append `sequential-pcm=1` while sequential analysis is selected.

The public regression project contains the position, channel, partial-read,
cancellation, pause, disposal, fallback, tagged-tempo, and long-tail tests.
Independent codec verification additionally requires FFmpeg:

```powershell
$env:AUDIOAUDITOR_SEQUENTIAL_CODEC_CHECK = '1'
dotnet test AudioAuditor.Core/RegressionTests --filter FullyQualifiedName~Sequential
```

The opt-in soak decodes 1,000 and 10,000 unique WAV, FLAC, and MP3 paths. These are
short-fixture scaling measurements, separate from full-song throughput:

```powershell
$env:AUDIOAUDITOR_SEQUENTIAL_SOAK = '1'
$env:AUDIOAUDITOR_SEQUENTIAL_SOAK_OUTPUT = "$env:TEMP/audioauditor-sequential-soak.json"
dotnet test AudioAuditor.Core/RegressionTests --filter FullyQualifiedName~SequentialAnalysisSoakTests
```
