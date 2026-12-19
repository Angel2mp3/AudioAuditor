# Local worker protocol, version 1

One process handles one input request. All integer framing and PCM values are
little-endian. Standard input is control traffic; standard output is responses.
No network listener or shared mutable application state is used.

Each message has a 12-byte header:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 4 | ASCII `AATH` |
| 4 | 2 | Protocol version, currently 1 |
| 6 | 2 | Message kind |
| 8 | 4 | Signed payload byte count, 0 through 1,048,576 |

Unknown versions/kinds, negative/oversized lengths, and truncated messages fail.
JSON uses camel-case properties, string enum names, and base64 byte sequences.
Named floating-point values in object distance metadata use JSON string values.

| Kind | Direction | Payload |
| --- | --- | --- |
| 1 Request | Client to worker | WorkerRequest JSON |
| 2 Cancel | Client to worker | Empty |
| 3 Facts | Worker to client | MajorSyncHeader JSON |
| 4 AccessUnit | Worker to client | AccessUnitMessage JSON, including branch flags |
| 5 Pcm | Worker to client | Binary PCM framing described below |
| 6 Metadata | Worker to client | MetadataMessage JSON with AU index, input timing, Evolution data and timed objects |
| 8 Completed | Worker to client | WorkerCompletion JSON with probe or verification result |
| 9 Failure | Worker to client | WorkerFailure JSON with input/protocol/cancelled code and message |

The first message must be Request. Only cancellation is accepted afterward. EOF
on the control channel after the request does not cancel work. A successfully
completed protocol exchange exits zero even when the analysis reports findings.
Failure is a separate response and a nonzero exit.

Request operations are Probe, Parse, Verify and Decode. Presentations default to
index 3 with the codec's highest-available fallback. Probe reads at most its byte
limit. Parse streams AU/metadata envelopes; Verify returns the complete parse
summary without reconstructing PCM; Decode also streams the selected PCM.
Detailed diagnostic retention is bounded; the final result retains all rule counts.

PCM payloads start with a 4-byte descriptor JSON length, followed by PcmDescriptor
JSON and then interleaved signed Int32 samples. There are no float conversions,
normalization, or audio-file container headers. Samples retain their signed 24-bit
values. The descriptor supplies rate, channel labels/count, sample position,
output timing, samples per channel, presentation, and duplicate status. Receivers
validate 1-16 channels, 0-160 samples per channel, supported sample rates, and the
exact byte count before allocating sample storage. Timed metadata travels separately.

The client requires explicit time and working-set limits. Memory uses the child
Process.WorkingSet64 value, refreshed every 50 ms. Cancellation has a default
2-second grace period; the child process tree is killed if it does not exit.
Standard error is drained with at most 8,192 characters retained. This is resource
control, not a security sandbox. Keys are explicit request data, never command-line
arguments; the worker clears its request key after processing and does not echo it.
