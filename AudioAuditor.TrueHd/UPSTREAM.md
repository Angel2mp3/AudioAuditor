# Reference and maintenance

- Upstream archive: `77ddc52e6ab41c59d8964cfe8e44140afa82342c`.
- Archive SHA-256: `4e51fe93d3d5fe75390a93967db0ec978ae4bca8331d1a4fe80aab26053da277`.
- Preserved baseline: `5d7171f8be50fba9b0640d1c079c96ea047c25bc`.
- Repaired reference: `b0e6d8f8b3bcb06c69de6e0d2a1805d8823be0c9`.
- Components: truehd 0.7.2, truehdd 0.6.2, vendored oamd 0.1.0.

Every component below follows the repaired reference. Archive code matches the
baseline; the repair restores full crate licenses. Repository-local contributor
guidance and a crate-local lockfile were excluded from the baseline. No independent
upstream oamd revision is available; its source is pinned by the repair commit.

| Rust source | Managed component | Regression evidence |
| --- | --- | --- |
| process/extract.rs | Reader/ | Fragmentation, offsets, timestamps, skipped/trailing bytes, recovery, fixed buffer |
| utils/bitstream_io.rs, crc.rs | Bitstream/ | Signed reads, Huffman trees, variable overflow, byte and bit-range CRC |
| structs/timestamp.rs, sync.rs | Headers/ | Both rate families and every fixture major header |
| process/mod.rs | Presentations/ | Syntax, dependencies, copies and highest-available fallback |
| structs/access_unit.rs, block.rs, restart_header.rs, substream.rs, channel.rs, filter.rs, matrix.rs | Parser/ | All fixture access units; invalid counts, spans, precision, matrices, capacity |
| utils/fifo.rs, timing.rs and parser checks | Verifier/ConformanceState.cs, FifoDepth.cs, HiresTiming.cs | Reference rule counts, latency and FIFO total/stream/overhead peaks |
| src/cli/verify/ | Verifier/TrueHdSession.cs | Whole-input accounting, recovery, bounded diagnostics, distinct outcomes |
| process/decode.rs, utils/dither.rs and decode-state updates in structs/ | Decoder/ | Byte comparison, source-derived digests, channel labels, restart/splice/lossless regressions |
| structs/evolution.rs, extra_data.rs, vendor/oamd/src/ | AtmosMetadata/ | Normalized metadata/timing, optional elements, fifth-step positions, dimensions, HMAC |
| Development-only comparison | tools/reference-oracle/ | Pin recorded in fixture/oracle manifests; direct binary PCM comparison |
| C# worker/client | Worker project | Separate transport/process checkpoint |

The CLI's DAMF/CAF/Wave64 packaging, display tables, disc-format eligibility
reports, macros and release automation are not ported. Stream facts and checks
are available as structured library results. No renderer, encoder or container
demuxer is included.

## Intentional differences

- Fixed extraction buffering requires callers to drain before pushing more data.
- Impossible substream counts fail during extraction; directory/length errors are
  rejected before slicing or allocation. Some diagnostics therefore occur earlier.
- Variable integers and residual/matrix shifts reject overflow instead of retaining
  wrapped malformed declarations. Explicit unchecked arithmetic preserves wrapping
  in the DSP paths where the reference requires it.
- Metadata elements are confined to their declared boundaries. Truncated or malformed
  bed elements fail with typed diagnostics rather than being silently skipped.
- Type A dither shifts above seven are rejected pending upstream clarification of
  signed-byte shifts. The available corpus does not exercise them.
- Block-header CRC and secondary Evolution protection are not verified by the
  reference path and are reported as unperformed when present. Primary protection
  requires an explicit key; no key is guessed or persisted.

## Rule identity accounting

Source rule names are retained where applicable. Three after-jump rule names are
formed from their base names. `extract.insufficient_data` becomes a normal
`TryRead=false`/stream-read boundary. The timestamp try-parser returns null on bad
sync/BCD, matching the reference extractor's discarded timestamp error.

The following reference guards are structural in this implementation: no-substream
and indexed-state accessors (no public mutable state index), invalid 4-bit channel
bounds, invalid 3-bit coefficient shifts, byte/word alignment, negative consumed
segment lengths, and reads beyond an access unit. Bounded readers and validated
slices enforce them before data-dependent work. A nonmajor initial format reports
missing initial sync. Decoder stream bounds are private and checked before use.
The observer always permits seamless-branch evaluation, matching the reference
default; checks that exist only with that policy disabled are not exposed as an
additional option. See [verification limits](README.md) for supported checks and explicit limitations.

## Maintenance policy

Review upstream monthly and before release. For a relevant fix, add a failing
managed regression first, translate the correction, then run focused and corpus
compatibility checks. Record the reviewed revision, components, evidence, and
intentional divergence. Record why an irrelevant change requires no translation.
Review runtime/package updates separately; never silently move the source pin.

| Date | Reference | Evidence |
| --- | --- | --- |
| 2026-10-30 | b0e6d8f | Initial managed port, reference PCM/metadata/conformance comparisons; no newer revision adopted |

## Issue audit and OAMD corrections (2026-10-30)

The source pin remains `b0e6d8f8b3bcb06c69de6e0d2a1805d8823be0c9`.
Three metadata interpretations intentionally diverge from that pin: depth factors
use [0.25, 0.5, 1.0, 2.0]; each object's completed block updates the gain predictor,
including inactive and reused blocks; the basic-info mask uses bit 1 for gain and
bit 0 for priority. These are also proposed in upstream oamd PR #1, so no duplicate
Rust contribution is prepared for them.

Basis: [ETSI TS 103 420 V1.2.1](https://www.etsi.org/deliver/etsi_ts/103400_103499/103420/01.02.01_60/ts_103420v010201p.pdf),
clauses 5.6.1.1.20, 5.6.1.4.1 and 5.6.4.12. `OamdSemanticsTests` covers all depth
indices, gain codes, inactive/reused-object inheritance and partial masks. Six
cases fail before the correction. Existing corpus metadata expectations and PCM
remain unchanged; no fixture, source pin or oracle golden file was rewritten.

An independently reproduced Rust CLI extraction loss can shorten output while
returning success (related to truehdd issues #19/#25 and #23). That CLI repair is
not a decoder algorithm change. `RecoveryReportingTests` confirms that managed
sessions and workers instead return Complete=false and failed conformance after
extraction loss, including with suppressed diagnostic details. Recovery can emit
partial PCM; it does not reconstruct missing duration or represent a complete
playback timeline. The worker's Completed message indicates transport completion,
not a successful conformance verdict. Consumers must inspect VerificationResult.

Open truehdd PR #40 implements a distinct streaming contract; #42 and #44 are
performance changes. They are not adopted here. Container demuxing, ADM/DAMF/CAF
export, frame-rate conversion and rendering remain outside this port.


## AudioAuditor 2.5 integration

The codec and regression sources are promoted into active .NET 10 projects. The protocol and process client live in the codec's Worker directory; the server and executable remain in the worker project. The reference revision and corpus expectations are unchanged. Rust remains development-only.

## Source facts and Atmos reporting (2026-11-02)

`VerificationResult.StreamFacts` adds bounded source facts to worker completion without changing PCM reconstruction or the source pin. The FBA object-presentation indication follows the pinned Rust CLI's `substream_info` bit 7 check. Successfully parsed OAMD payloads are counted separately; an arbitrary Evolution envelope is not Atmos evidence. The existing OAMD semantic corrections remain in effect.

Channel facts describe the available channel-based presentations (0–2), independently of the requested PCM output and object presentation. Repeated identical layouts are coalesced, changing layouts are marked, and retained layout variants are bounded. Older worker results without these facts remain readable and cannot establish a current Atmos classification. Metadata signaling is distinct from protection verification and Atmos rendering.
