# Managed TrueHD and MLP

AudioAuditor's managed parser, verifier and signed 24-bit PCM decoder. Targets .NET 10 and follows the repaired truehd/truehdd reference pinned in [UPSTREAM.md](UPSTREAM.md).

The library provides bounded header identification, access-unit parsing, presentation selection, conformance diagnostics and Evolution/OAMD metadata. AudioAuditor runs full parsing and decoding through `AudioAuditor.TrueHd.Worker`; Rust is used only for development compatibility checks.

Raw TrueHD FBA and MLP FBB inputs work without FFmpeg. AudioAuditor's optional FFmpeg tools extract tracks from supported containers without transcoding; the managed worker reconstructs PCM.

Conformance, decoded-lossless checks, extraction completeness and Evolution protection are independent results. A completed worker exchange does not establish that every check was performed. Recovery gaps remain incomplete; recovered audio cannot be converted successfully or trigger deletion of its source.

OAMD v0 is supported. Other OAMD versions and unsupported dither declarations fail explicitly. Block-header CRC and secondary Evolution protection remain unperformed; primary protection requires an explicit key. No encoder or Atmos object renderer is included. Ordinary PCM conversion does not retain encoded Atmos metadata.

Build the main solution, then run `dotnet test AudioAuditor.TrueHd.Tests -c Release`. Tests outside the `PublicCI` category require the pinned reference corpus and Rust oracle, which are not distributed; set `TRUEHD_REFERENCE_ROOT` to their folder to run them.
